/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-H2 (lane bundle-history-stores-honest, member governance-history-reads-cannot-tell-could-not-read-from-empty): what
/// a history store returns is either what was stored or an explicit could-not-read that every caller shows as such,
/// never an empty result that reads as "no history". The census of the read methods is <c>HistoryReadCensusTests</c>;
/// this class proves the behaviour.
///
/// <para>Each read is made to FAIL two real ways, on files this build made on a scratch folder (ruling R2): a store
/// encrypted under a key nobody here has (the refusal path: StoreRefused) and a healthy store with 64 bytes overwritten
/// inside each page the read's table took (critic C18: CORRUPT, StoreRefused false). A healthy empty store is the
/// control (a read, not a failure). The callers in the shape table are driven through their real methods: G5 rendered;
/// G1/G3 (CioDashboard.OnInitializedAsync), G9 (Health.RefreshHealth), G11 (BaselineProgress.Load) and G15
/// (PerformanceTrends.LoadData) off a renderer; G2/G7/G10 (CheckExecutionService), G4 (AssessmentRehydrationService),
/// G6, G8, G12, G13 (a damaged prior-day row), G14 and G18; G17 in Private/HistoryReadReportTrendTests.</para>
///
/// <para>Every new member is reached BY NAME, so this class compiles against the base build (dev 12a23d24) and runs there
/// RED on behaviour: the base reads fold the failure into an empty result.</para>
/// </summary>
public sealed class HistoryReadCouldNotReadTests : IDisposable
{
    private const string CouldNotReadText = "The history store could not be read just now. The application log has the reason.";
    private const string StoreRefusedText = "The history store was refused: its key is missing or does not open it.";

    private readonly ITestOutputHelper _out;
    private readonly string _root;
    private readonly List<IDisposable> _owned = new();

    public HistoryReadCouldNotReadTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(Path.GetTempPath(), "hrcnr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _owned) try { d.Dispose(); } catch { /* test cleanup */ }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }

    // ── fixtures ─────────────────────────────────────────────────────────────────────────────────

    private string NewDir(string tag)
    {
        var d = Path.Combine(_root, tag + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>A governance-history.db encrypted under a key nobody here has: every open refuses (StoreRefused).</summary>
    internal static void MakeForeignKeyStore(string path)
    {
        using (var foreign = new SqliteConnection($"Data Source={path};Mode=ReadWriteCreate;Pooling=False"))
        {
            foreign.Open();
            using var cmd = foreign.CreateCommand();
            cmd.CommandText = "PRAGMA key = 'not-the-product-key'; CREATE TABLE x (a INTEGER); INSERT INTO x VALUES (1);";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private GovernanceHistoryService Gov(string dir)
    {
        var s = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
        _owned.Add(s);
        return s;
    }

    private HistoricalPerformanceService Hps(string dir)
    {
        var s = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(dir, "governance-history.db"));
        _owned.Add(s);
        return s;
    }

    /// <summary>Fills <paramref name="table"/> from its own column list; <paramref name="values"/> pins a column's value
    /// per row; any other TEXT gets 120 characters of padding so the rows take many pages.</summary>
    private static void Fill(string path, string table, int rows, IReadOnlyDictionary<string, Func<int, object>> values)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        var cols = new List<(string Name, string Type, bool Pk)>();
        using (var info = c.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            using var r = info.ExecuteReader();
            while (r.Read()) cols.Add((r.GetString(1), r.GetString(2).ToUpperInvariant(), r.GetInt32(5) > 0));
        }
        Assert.True(cols.Count > 0, $"{table} does not exist");
        // Only a single INTEGER PRIMARY KEY is the rowid (left to SQLite); a column of a composite key is filled.
        var rowid = cols.Count(x => x.Pk) == 1 ? cols.FirstOrDefault(x => x.Pk && x.Type == "INTEGER").Name : null;
        var use = cols.Where(x => x.Name != rowid).ToList();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {table} ({string.Join(",", use.Select(x => x.Name))}) VALUES ({string.Join(",", use.Select((_, k) => "$p" + k))});";
        var ps = use.Select((_, k) => cmd.Parameters.Add(new SqliteParameter("$p" + k, null))).ToList();
        for (var i = 0; i < rows; i++)
        {
            for (var k = 0; k < use.Count; k++)
            {
                var (name, type, _) = use[k];
                ps[k].Value = values.TryGetValue(name, out var f) ? f(i)
                    : type.Contains("INT") ? i % 2
                    : type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") ? i * 1.0
                    : (object)("pad-" + i + "-" + new string('p', 120));
            }
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static long Pages(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        Scalar(c, "PRAGMA wal_checkpoint(TRUNCATE);");
        return Scalar(c, "PRAGMA page_count;");
    }

    /// <summary>C18: overwrite 64 bytes in the middle of every page from <paramref name="first"/> to <paramref name="last"/>
    /// (the pages the fill took: the read's table and its indexes, never the schema), with every handle released.</summary>
    internal static void CorruptPages(string path, long first, long last)
    {
        long pageSize;
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        {
            Scalar(c, "PRAGMA wal_checkpoint(TRUNCATE);");
            pageSize = Scalar(c, "PRAGMA page_size;");
        }
        SqliteConnection.ClearAllPools();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var junk = Enumerable.Repeat((byte)0xA5, 64).ToArray();
            for (var p = first; p <= last; p++)
            {
                f.Position = (p - 1) * pageSize + pageSize / 2;
                f.Write(junk, 0, junk.Length);
            }
        }
        SqliteConnection.ClearAllPools();
    }

    private static object? Invoke(object svc, string method, params object?[] args)
    {
        var m = svc.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(x => x.Name == method && x.GetParameters().Length == args.Length);
        var r = m.Invoke(svc, args);
        if (r is Task t)
        {
            t.GetAwaiter().GetResult();
            r = t.GetType().GetProperty("Result")?.GetValue(t);
        }
        return r;
    }

    /// <summary>The read's verdict: a HistoryRead's CouldNotRead/StoreRefused; the base's (rows, failed) tuple; anything
    /// else (a bare list) said nothing, which is the fold this lane removes.</summary>
    private static (bool CouldNotRead, bool StoreRefused) Verdict(object? r)
    {
        var p = r?.GetType().GetProperty("CouldNotRead");
        if (p != null) return ((bool)p.GetValue(r)!, (bool)r!.GetType().GetProperty("StoreRefused")!.GetValue(r)!);
        if (r is ITuple t && t.Length == 2 && t[1] is bool failed) return (failed, false);
        return (false, false);
    }

    private sealed record ReadCase(string Store, string Table, int Rows, Func<string, IReadOnlyDictionary<string, Func<int, object>>> Values,
        Func<object, object?> Read);

    private static readonly string Now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
    private static string Day(int back) => DateTime.UtcNow.Date.AddDays(-back).ToString("yyyy-MM-dd");

    private static Dictionary<string, Func<int, object>> V(params (string Col, Func<int, object> F)[] v) => v.ToDictionary(x => x.Col, x => x.F);

    private static readonly IReadOnlyDictionary<string, Func<int, object>> CheckRows =
        V(("server_name", _ => "SRV"), ("recorded_at", _ => Now), ("check_id", _ => "CHK"), ("verdict", _ => DBNull.Value),
          ("error_message", _ => DBNull.Value), ("cannot_see", _ => DBNull.Value), ("cannot_see_reason", _ => DBNull.Value),
          ("offenders_json", _ => DBNull.Value), ("passed", i => i % 2));

    private static readonly Dictionary<string, ReadCase> Cases = new()
    {
        ["GetTrend"] = new("gov", "governance_history", 1500, _ => V(("server_name", _ => "SRV"), ("recorded_at", _ => Now), ("band", _ => "Gold")),
            s => Invoke(s, "GetTrend", "SRV", 90)),
        ["LoadLatestCheckResults"] = new("gov", "check_results", 1500, _ => CheckRows, s => Invoke(s, "LoadLatestCheckResults", "SRV", 7)),
        ["LoadLastKnownResults"] = new("gov", "check_results", 1500, _ => CheckRows, s => Invoke(s, "LoadLastKnownResults", "SRV", null, 7)),
        ["GetCheckHistory"] = new("gov", "check_results", 1500, _ => CheckRows, s => Invoke(s, "GetCheckHistory", "CHK", 90)),
        ["GetCheckIdsWithHistory"] = new("gov", "check_results", 1500, _ => CheckRows, s => Invoke(s, "GetCheckIdsWithHistory", 90)),
        ["GetLatestHealthScoreAsync"] = new("gov", "health_score_history", 3000,
            _ => V(("server_name", _ => "SRV"), ("recorded_date", i => Day(2999 - i)), ("composite_score", _ => 70)),
            s => Invoke(s, "GetLatestHealthScoreAsync", "SRV", DateTime.UtcNow.Date.AddDays(-1), null)),
        ["GetHealthScoreTrend"] = new("gov", "health_score_history", 3000,
            _ => V(("server_name", _ => "SRV"), ("recorded_date", i => Day(2999 - i)), ("composite_score", _ => 70)),
            s => Invoke(s, "GetHealthScoreTrend", "SRV", 30)),
        ["HasBaseline"] = new("gov", "baselines", 1500,
            _ => V(("server_name", _ => "SRV"), ("is_active", _ => 1), ("captured_at", _ => Now), ("reason", _ => DBNull.Value)),
            s => Invoke(s, "HasBaseline", "SRV")),
        ["ComputeTransitions"] = new("gov", "baseline_check_results", 2000,
            _ => V(("baseline_id", _ => 1L), ("check_id", i => "CHK-" + i), ("passed", i => i % 2), ("verdict", _ => DBNull.Value)),
            s => Invoke(s, "ComputeTransitions", "SRV", Array.Empty<CheckResult>(), 50)),
        ["TryGetHourlyWaitStats"] = new("hps", "wait_stats_hourly", 1500,
            _ => V(("server_name", _ => "SRV"), ("hour_utc", i => DateTime.UtcNow.AddMinutes(-i - 5).ToString("o")), ("wait_type", i => "W" + (i % 7))),
            s => Invoke(s, "TryGetHourlyWaitStats", "SRV", DateTime.UtcNow.AddDays(-30), DateTime.UtcNow, null)),
        ["GetDailyWaitStats"] = new("hps", "wait_stats_daily", 1500,
            _ => V(("server_name", _ => "SRV"), ("day_utc", _ => Day(1)), ("wait_type", i => "W" + i)),
            s => Invoke(s, "GetDailyWaitStats", "SRV", DateTime.UtcNow.AddDays(-30), DateTime.UtcNow, null)),
        ["GetKnownWaitTypes"] = new("hps", "wait_stats_hourly", 1500,
            _ => V(("server_name", _ => "SRV"), ("hour_utc", i => DateTime.UtcNow.AddMinutes(-i - 5).ToString("o")), ("wait_type", i => "W" + i)),
            s => Invoke(s, "GetKnownWaitTypes", "SRV")),
    };

    public static IEnumerable<object[]> ReadNames() => Cases.Keys.OrderBy(k => k).Select(k => new object[] { k });

    private object Service(string store, string dir) => store == "gov" ? Gov(dir) : Hps(dir);

    // ── the reads ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ReadNames))]
    public void A_refused_store_reads_as_could_not_read_not_as_empty(string read)
    {
        var c = Cases[read];
        var dir = NewDir("refused");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var svc = Service(c.Store, dir);
        var verdict = Verdict(c.Read(svc));
        _out.WriteLine($"{read} under a refused store: CouldNotRead={verdict.CouldNotRead} StoreRefused={verdict.StoreRefused}");
        Assert.True(verdict.CouldNotRead, $"{read}: a refused store read as an empty result (INV-H2)");
        Assert.True(verdict.StoreRefused, $"{read}: the refusal must be told apart from a failed read");
    }

    [Theory]
    [MemberData(nameof(ReadNames))]
    public void A_corrupted_store_reads_as_could_not_read_not_as_empty(string read)
    {
        var c = Cases[read];
        var dir = NewDir("corrupt");
        var path = Path.Combine(dir, "governance-history.db");
        var svc = Service(c.Store, dir);
        if (read == "ComputeTransitions")
        {
            // The baseline itself reads (Found); only its frozen checks are corrupted: rows G10/G11.
            Fill(path, "baselines", 1, V(("server_name", _ => "SRV"), ("is_active", _ => 1), ("captured_at", _ => Now), ("reason", _ => DBNull.Value)));
        }
        var first = Pages(path) + 1;
        Fill(path, c.Table, c.Rows, c.Values(path));
        var last = Pages(path);
        Assert.True(last >= first + 3, $"{read}: the fill took only {last - first + 1} pages");
        var healthy = Verdict(c.Read(svc));
        Assert.False(healthy.CouldNotRead, $"{read}: the healthy filled store must read");
        CorruptPages(path, first, last);
        var verdict = Verdict(c.Read(svc));
        _out.WriteLine($"{read} with pages {first}-{last} corrupted: CouldNotRead={verdict.CouldNotRead} StoreRefused={verdict.StoreRefused}");
        Assert.True(verdict.CouldNotRead, $"{read}: a corrupted store read as an empty result (INV-H2)");
        Assert.False(verdict.StoreRefused, $"{read}: corruption is not the key's refusal");
    }

    [Theory]
    [MemberData(nameof(ReadNames))]
    public void An_empty_healthy_store_is_a_read_not_a_failure(string read)
    {
        var c = Cases[read];
        var svc = Service(c.Store, NewDir("empty"));
        Assert.False(Verdict(c.Read(svc)).CouldNotRead, $"{read}: an empty store is 'nothing stored', not could-not-read");
    }

    // ── the sentences ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_two_sentences_are_the_baseline_pages_existing_words()
    {
        var t = typeof(GovernanceHistoryService).Assembly.GetType("SQLTriage.Data.Services.HistoryRead");
        Assert.NotNull(t);
        Assert.Equal(CouldNotReadText, t!.GetField("CouldNotReadText")!.GetValue(null));
        Assert.Equal(StoreRefusedText, t.GetField("StoreRefusedText")!.GetValue(null));
        // C12: copied, never new wording. Both come from Pages/BaselineProgress.razor, which keeps its own markup.
        var markup = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Markup", "BaselineProgress.razor"));
        var flat = System.Text.RegularExpressions.Regex.Replace(markup, @"\s+", " ");
        Assert.Contains("The history store was refused: its key is missing or does not open it.", flat, StringComparison.Ordinal);
        Assert.Contains("The history store could not be read just now", flat, StringComparison.Ordinal);
        Assert.Contains("The application log has the reason.", flat, StringComparison.Ordinal);
    }

    // ── the callers ──────────────────────────────────────────────────────────────────────────────

    private sealed class TestNav : NavigationManager
    {
        public TestNav() => Initialize("http://localhost/", "http://localhost/checks/trend/CHK");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>G5: the check-trend page, RENDERED, says the store was refused, not "No history recorded".</summary>
    [Fact]
    public async Task G5_the_check_trend_page_says_could_not_read_not_no_history()
    {
        var dir = NewDir("g5");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
        services.AddSingleton(Gov(dir));
        services.AddSingleton<NavigationManager, TestNav>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<SQLTriage.Pages.CheckTrend>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["CheckId"] = "CHK" }));
            return output.ToHtmlString();
        });
        _out.WriteLine(html.Length > 600 ? html[..600] : html);
        Assert.DoesNotContain("No history recorded", html, StringComparison.Ordinal);
        Assert.Contains(StoreRefusedText, System.Net.WebUtility.HtmlDecode(html), StringComparison.Ordinal);
    }

    /// <summary>G6: a page that links findings to their trend shows no links AND the sentence once (QuickCheck, Checks).</summary>
    [Theory]
    [InlineData(typeof(SQLTriage.Pages.QuickCheck), "GovHistory", "LoadTrendLinks")]
    [InlineData(typeof(SQLTriage.Pages.Checks), "History", "LoadOutcomes")]
    public void G6_trend_links_say_could_not_read(Type page, string inject, string load)
    {
        var dir = NewDir("g6");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var c = Activator.CreateInstance(page)!;
        ComponentProbe.Inject(c, inject, Gov(dir));
        if (page == typeof(SQLTriage.Pages.Checks)) ComponentProbe.SetField(c, "_selectedServer", "");
        // The load method is void (no Task): invoked directly, not through ComponentProbe.Call.
        var loader = page.GetMethod(load, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(loader != null, $"{page.Name}.{load} not found");
        loader!.Invoke(c, null);
        var ids = (HashSet<string>)ComponentProbe.Field(c, "_idsWithHistory")!;
        Assert.Empty(ids);
        Assert.Equal(StoreRefusedText, ComponentProbe.Field(c, "_trendLinksNote"));
    }

    private static T Unbuilt<T>(params (string Field, object? Value)[] fields) where T : class
    {
        var o = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach (var (f, v) in fields) ComponentProbe.SetField(o, f, v);
        return o;
    }

    /// <summary>G8: the executive trend under a refused store is LookupFailed, never NoPriorSnapshot.</summary>
    [Fact]
    public async Task G8_the_health_trend_is_lookup_failed_not_no_prior_snapshot()
    {
        var dir = NewDir("g8");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var exec = Unbuilt<ExecutiveHealthService>(("_historyService", Gov(dir)), ("_logger", NullLogger<ExecutiveHealthService>.Instance));
        var m = typeof(ExecutiveHealthService).GetMethod("GetTrendAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)m.Invoke(exec, new object[] { "SRV", 70 })!;
        await task;
        var tuple = (ITuple)task.GetType().GetProperty("Result")!.GetValue(task)!;
        Assert.Equal("LookupFailed", tuple[1]!.ToString());
    }

    /// <summary>G12: performance under a refused history is the collection-failed state, never "no history yet, 100".</summary>
    [Fact]
    public void G12_performance_is_not_full_points_when_the_history_could_not_be_read()
    {
        var dir = NewDir("g12");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var exec = Unbuilt<ExecutiveHealthService>(("_perfHistory", Hps(dir)), ("_logger", NullLogger<ExecutiveHealthService>.Instance),
            ("_perfSignalPrefixes", new[] { "CXPACKET" }));
        var m = typeof(ExecutiveHealthService).GetMethod("ScorePerformance", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var d = m.Invoke(exec, new object[] { "SRV" })!;
        var state = d.GetType().GetProperty("State")!.GetValue(d)!.ToString();
        var summary = (string)d.GetType().GetProperty("Summary")!.GetValue(d)!;
        _out.WriteLine($"G12: state={state} summary={summary}");
        Assert.Equal("CollectionFailed", state);
        Assert.DoesNotContain("No saturation wait-stat history yet", summary, StringComparison.Ordinal);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (Entries) Entries.Add((logLevel, formatter(state, exception))); }
    }

    /// <summary>G14 and G18: learning a baseline from a history that could not be read warns once; it is not "nothing to learn".</summary>
    [Fact]
    public async Task G14_G18_baseline_learning_warns_when_the_history_could_not_be_read()
    {
        var dir = NewDir("g14");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var log = new ListLogger<PerformanceBaselineService>();
        var pbs = Unbuilt<PerformanceBaselineService>(("_historical", Hps(dir)), ("_logger", log));
        var learned = await pbs.LearnBaselineAsync("SRV", "CXPACKET");
        Assert.Equal(0, learned);
        await pbs.LearnAllBaselinesAsync("SRV");
        foreach (var e in log.Entries) _out.WriteLine($"{e.Level}: {e.Message}");
        Assert.Contains(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("could not be read") && e.Message.Contains("CXPACKET"));
        Assert.Contains(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("wait types") && e.Message.Contains("could not be read"));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("nothing to learn"));
    }

    // ── the callers, fix round 1 (gate finding F1): every G row driven, a page through its own load method ────────

    /// <summary>StateHasChanged needs a render handle, which only a renderer assigns. ComponentBase returns early while a
    /// render is queued, so marking one queued makes the call a no-op off a renderer (the DashboardSavePanelIdentityTests
    /// shape). If the framework renames the field this fails loudly rather than passing.</summary>
    private static void NeutraliseRender(ComponentBase component)
    {
        var queued = typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(queued != null, "ComponentBase._hasPendingQueuedRender is gone; this off-renderer drive needs another way to make StateHasChanged a no-op.");
        queued!.SetValue(component, true);
    }

    /// <summary>A private readonly dictionary field of <typeparamref name="T"/>, made empty (GetUninitializedObject skips
    /// field initialisers), with the type read from the field so the test names no more product types than it needs.</summary>
    private static object EmptyFieldValue<T>(string field)
    {
        var f = typeof(T).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
        return Activator.CreateInstance(f.FieldType, StringComparer.OrdinalIgnoreCase)!;
    }

    private static ServerConnectionManager Manager(string dir, string server)
    {
        var m = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(dir, "server-connections.json"));
        m.AddConnection(new ServerConnection { ServerNames = server });
        Assert.Single(m.GetEnabledConnections());
        return m;
    }

    private static CheckResult Row(string server, string id, bool passed) => new()
    {
        CheckId = id, CheckName = id, InstanceName = server, Category = "Security", Severity = "High",
        Passed = passed, Verdict = "", Message = "", ScoreWeight = 1, EffortHours = 1,
    };

    /// <summary>A check executor holding <paramref name="runs"/> in memory and reading persisted results from
    /// <paramref name="gov"/> (null: none). Only the fields GetResults, ResolveComposite and GetBaselineTransitions read.</summary>
    private static CheckExecutionService Executor(GovernanceHistoryService? gov, params (string Server, List<CheckResult> Rows)[] runs)
    {
        var byInstance = new System.Collections.Concurrent.ConcurrentDictionary<string, List<CheckResult>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (s, r) in runs) byInstance[s] = r;
        return Unbuilt<CheckExecutionService>(("_logger", NullLogger<CheckExecutionService>.Instance), ("_historyService", gov),
            ("_resultsByInstance", byInstance),
            ("_lastRunResults", new System.Collections.Concurrent.ConcurrentDictionary<string, List<CheckResult>>(StringComparer.OrdinalIgnoreCase)));
    }

    private sealed class FixedWeights : IGovernanceWeightsProvider
    {
        public GovernanceWeights Current { get; } = new();
        public event EventHandler? WeightsChanged { add { } remove { } }   // never raised: fixed weights
    }

    /// <summary>A loopback browser circuit on a default (dormant) RBAC config: the DashboardSavePanelIdentityTests shape.</summary>
    private static async Task<AppUserState> LoopbackUser(string dir)
    {
        var rbacConfig = Path.Combine(dir, "rbac-config.json");
        File.WriteAllText(rbacConfig, System.Text.Json.JsonSerializer.Serialize(new RbacConfig()));
        var rbac = new RbacService(NullLogger<RbacService>.Instance, rbacConfig, Path.Combine(dir, "rbac-users.json"));
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("::ffff:127.0.0.1");
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.AspNetCore.Http.IHttpContextAccessor>(new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = ctx });
        var state = new AppUserState(HostEnvironmentInfo.BrowserHosted, rbac, services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
        await state.InitAsync();
        return state;
    }

    /// <summary>
    /// G1 and G3: the CIO dashboard over a refused store, driven through its own OnInitializedAsync. The trend
    /// (<c>_trendNote</c>), the per-server sparkline (<c>_sparklineNote</c>) and the saved results (<c>_historyNote</c>)
    /// each carry the sentence; the results still fall back to live data (the sparkline row exists only because the
    /// live results were used). Mutant GT6 (the trend's note dropped) turns this red.
    /// </summary>
    [Fact]
    public async Task G1_G3_the_cio_dashboard_says_could_not_read_for_the_trend_the_sparkline_and_the_saved_results()
    {
        var dir = NewDir("g1");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var page = new SQLTriage.Pages.CioDashboard();
        NeutraliseRender(page);
        ComponentProbe.Inject(page, "UserSettings", new UserSettingsService(Path.Combine(dir, "user-settings.json")));
        ComponentProbe.Inject(page, "ConnectionManager", Manager(dir, "SRV"));
        ComponentProbe.Inject(page, "ConnectionHealth",
            Unbuilt<ConnectionHealthService>(("_canonicalName", EmptyFieldValue<ConnectionHealthService>("_canonicalName"))));
        ComponentProbe.Inject(page, "HealthService", Unbuilt<ExecutiveHealthService>(("_logger", NullLogger<ExecutiveHealthService>.Instance)));
        ComponentProbe.Inject(page, "HistoryService", Gov(dir));
        ComponentProbe.Inject(page, "CheckExecutor", Executor(null, ("SRV", new List<CheckResult> { Row("SRV", "CHK-1", false), Row("SRV", "CHK-2", true) })));
        ComponentProbe.Inject(page, "GovernanceService", new GovernanceService(NullLogger<GovernanceService>.Instance, new FixedWeights()));
        ComponentProbe.Inject(page, "CheckRepo", Unbuilt<CheckRepositoryService>(("_checks", new List<SqlCheck>())));
        ComponentProbe.Inject(page, "Toast", new ToastService());
        ComponentProbe.Inject(page, "Logger", NullLogger<SQLTriage.Pages.CioDashboard>.Instance);

        await ComponentProbe.Call(page, "OnInitializedAsync");

        var spark = (System.Collections.IDictionary)ComponentProbe.Field(page, "_sparklineNote")!;
        _out.WriteLine($"G1/G3: trend={ComponentProbe.Field(page, "_trendNote")} history={ComponentProbe.Field(page, "_historyNote")} sparklines={spark.Count}");
        Assert.Equal(StoreRefusedText, ComponentProbe.Field(page, "_trendNote"));
        Assert.Equal(StoreRefusedText, ComponentProbe.Field(page, "_historyNote"));
        Assert.Equal(StoreRefusedText, spark["SRV"]);
    }

    /// <summary>G2, G7 and G10: the check executor over a refused store. GetResults adds nothing and the read logs ONE
    /// Warning naming the store (G2); the baseline composite falls back to the pass rate and the read logs ONE Warning,
    /// no longer Debug (G7); GetBaselineTransitions carries CouldNotRead and StoreRefused to its caller (G10).</summary>
    [Fact]
    public void G2_G7_G10_the_check_executor_warns_once_per_failed_read_and_carries_could_not_read()
    {
        var dir = NewDir("g2");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var log = new ListLogger<GovernanceHistoryService>();
        var gov = new GovernanceHistoryService(log, 365, dir);
        _owned.Add(gov);
        var exec = Executor(gov);
        List<string> NewWarnings(Action a)
        {
            int n;
            lock (log.Entries) n = log.Entries.Count;
            a();
            lock (log.Entries)
                return log.Entries.Skip(n).Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).Select(e => e.Message).ToList();
        }

        List<CheckResult>? rows = null;
        var g2 = NewWarnings(() => rows = exec.GetResults("SRV", 50));
        _out.WriteLine("G2 warnings: " + string.Join(" | ", g2));
        Assert.Empty(rows!);
        Assert.Contains("governance-history.db", Assert.Single(g2), StringComparison.Ordinal);

        var scored = new List<CheckResult> { Row("SRV", "CHK-1", true), Row("SRV", "CHK-2", false) };
        var resolve = typeof(CheckExecutionService).GetMethod("ResolveComposite", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var composite = 0;
        var g7 = NewWarnings(() => composite = (int)resolve.Invoke(exec, new object[] { "SRV", scored })!);
        _out.WriteLine($"G7 composite={composite} warnings: " + string.Join(" | ", g7));
        Assert.Equal(50, composite);
        Assert.Contains("GetLatestHealthScoreAsync failed", Assert.Single(g7), StringComparison.Ordinal);

        var transitions = typeof(CheckExecutionService).GetMethod("GetBaselineTransitions")!.Invoke(exec, new object[] { "SRV" });
        var verdict = Verdict(transitions);
        Assert.True(verdict.CouldNotRead, "G10: GetBaselineTransitions over a refused store read as 'no baseline'");
        Assert.True(verdict.StoreRefused, "G10: the refusal must reach the caller");
    }

    /// <summary>G4: the rehydrated audit grid names a configured server whose history could not be read (its
    /// NotRunReason is the sentence), while another server's imported run is restored. Mutant GT4 turns this red.</summary>
    [Fact]
    public void G4_the_restored_grid_names_the_server_whose_history_could_not_be_read()
    {
        var dir = NewDir("g4");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var imported = new List<CheckResult> { Row("IMP", "CHK-1", true), Row("IMP", "CHK-2", false) };
        foreach (var r in imported) r.ImportedAtUtc = DateTime.UtcNow;
        var state = new QuickCheckStateService();
        var svc = new AssessmentRehydrationService(state, Manager(dir, "SRV"), new SQLTriage.Tests.Editions.CountingSeatRegister(), Gov(dir), null!,
            Executor(null, ("IMP", imported)));

        Assert.True(svc.EnsureLastRunLoaded(), "the imported run must restore, so the grid is committed");
        foreach (var s in state.ServerSummaries) _out.WriteLine($"G4 summary {s.InstanceName}: total={s.TotalChecks} reason={s.NotRunReason}");
        var unread = state.ServerSummaries.SingleOrDefault(s => s.InstanceName == "SRV");
        Assert.True(unread != null, "G4: the server whose history could not be read is missing from the grid (read as never run)");
        Assert.Equal(StoreRefusedText, unread!.NotRunReason);
    }

    /// <summary>G9: the health page over a refused store, driven through RefreshHealth: the server's trend carries the
    /// sentence, not an empty chart. Mutant GT5 turns this red.</summary>
    [Fact]
    public async Task G9_the_health_page_says_could_not_read_in_place_of_the_trend()
    {
        var dir = NewDir("g9");
        MakeForeignKeyStore(Path.Combine(dir, "governance-history.db"));
        var page = new SQLTriage.Pages.Health();
        NeutraliseRender(page);
        ComponentProbe.Inject(page, "ConnectionManager", Manager(dir, "SRV"));
        ComponentProbe.Inject(page, "ExecutiveHealth", Unbuilt<ExecutiveHealthService>(("_logger", NullLogger<ExecutiveHealthService>.Instance)));
        ComponentProbe.Inject(page, "HealthCheckService",
            Unbuilt<HealthCheckService>(("_healthByServer", EmptyFieldValue<HealthCheckService>("_healthByServer"))));
        ComponentProbe.Inject(page, "HistoryService", Gov(dir));
        ComponentProbe.Inject(page, "Toast", new ToastService());

        await ComponentProbe.Call(page, "RefreshHealth");

        var notes = (System.Collections.IDictionary)ComponentProbe.Field(page, "_trendNotes")!;
        Assert.True(notes.Contains("SRV"), "G9: the health trend over a refused store carries no note (reads as an empty chart)");
        Assert.Equal(StoreRefusedText, notes["SRV"]);
    }

    /// <summary>G11: the baseline page, driven through its own Load, with the baseline found and its frozen checks
    /// corrupted (critic C18): the transitions note is the could-not-read sentence. Mutant GT7 turns this red.</summary>
    [Fact]
    public async Task G11_the_baseline_page_says_could_not_read_when_the_frozen_checks_could_not_be_read()
    {
        var dir = NewDir("g11");
        var path = Path.Combine(dir, "governance-history.db");
        var gov = Gov(dir);
        var c = Cases["ComputeTransitions"];
        Fill(path, "baselines", 1, V(("server_name", _ => "SRV"), ("is_active", _ => 1), ("captured_at", _ => Now), ("reason", _ => DBNull.Value)));
        var first = Pages(path) + 1;
        Fill(path, c.Table, c.Rows, c.Values(path));
        CorruptPages(path, first, Pages(path));

        var user = await LoopbackUser(dir);
        Assert.True(user.IsAuthorized("manage_servers"), "the fixture circuit must be allowed to see the baseline page, or Load returns first");
        var page = new SQLTriage.Pages.BaselineProgress { ServerName = "SRV" };
        ComponentProbe.Inject(page, "HistoryService", gov);
        ComponentProbe.Inject(page, "Execution", Executor(gov));
        ComponentProbe.Inject(page, "UserState", user);
        typeof(SQLTriage.Pages.BaselineProgress).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

        _out.WriteLine($"G11: baselineRead={ComponentProbe.Field(page, "_baselineRead")} note={ComponentProbe.Field(page, "_transitionsNote")}");
        Assert.Equal("Found", ComponentProbe.Field(page, "_baselineRead")!.ToString());
        Assert.Equal(CouldNotReadText, ComponentProbe.Field(page, "_transitionsNote"));
    }

    /// <summary>A wait-stat hour no reader can parse: a real hour with a suffix, so it still sorts inside its window and
    /// the read that reaches it fails (a damaged row, not a damaged page).</summary>
    private static string BrokenHour(DateTime at) => at.ToString("o") + "!";

    /// <summary>G13: today's wait-stat rows read and the prior day's could not: the performance summary does not call the
    /// trend "stable"; it says the history could not be read.</summary>
    [Fact]
    public void G13_performance_does_not_call_the_prior_day_stable_when_it_could_not_be_read()
    {
        var dir = NewDir("g13");
        var hps = Hps(dir);
        var path = Path.Combine(dir, "governance-history.db");
        var now = DateTime.UtcNow;
        Fill(path, "wait_stats_hourly", 11, V(("server_name", _ => "SRV"),
            ("hour_utc", i => i < 10 ? now.AddMinutes(-30 - i * 60).ToString("o") : BrokenHour(now.AddHours(-36))),
            ("wait_type", _ => "CXPACKET"), ("avg_wait_time_ms", _ => 100.0)));
        Assert.False(Verdict(Invoke(hps, "TryGetHourlyWaitStats", "SRV", now.AddHours(-24), DateTime.UtcNow, null)).CouldNotRead,
            "fixture: today's rows must read");
        Assert.True(Verdict(Invoke(hps, "TryGetHourlyWaitStats", "SRV", now.AddHours(-48), now.AddHours(-24), null)).CouldNotRead,
            "fixture: the prior day must fail to read");

        var exec = Unbuilt<ExecutiveHealthService>(("_perfHistory", hps), ("_logger", NullLogger<ExecutiveHealthService>.Instance),
            ("_perfSignalPrefixes", new[] { "CXPACKET" }));
        var d = typeof(ExecutiveHealthService).GetMethod("ScorePerformance", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(exec, new object[] { "SRV" })!;
        var summary = (string)d.GetType().GetProperty("Summary")!.GetValue(d)!;
        _out.WriteLine($"G13: {summary}");
        Assert.DoesNotContain("stable", summary, StringComparison.Ordinal);
        Assert.Contains(CouldNotReadText, summary, StringComparison.Ordinal);
    }

    /// <summary>G15: the performance-trends page (live-monitoring builds only), driven through LoadData on the hourly
    /// view: the wait-type list reads, the hourly read fails on a damaged row, and the page's note is the sentence, not
    /// "no rollup data yet".</summary>
    [Fact]
    public async Task G15_performance_trends_says_could_not_read_when_the_hourly_read_fails()
    {
        var pageType = typeof(GovernanceHistoryService).Assembly.GetType("SQLTriage.Pages.PerformanceTrends");
        if (pageType == null) return;   // pruned from this build profile (live monitoring off in community)
        var dir = NewDir("g15");
        var hps = Hps(dir);
        var path = Path.Combine(dir, "governance-history.db");
        var now = DateTime.UtcNow;
        Fill(path, "wait_stats_hourly", 6, V(("server_name", _ => "SRV"),
            ("hour_utc", i => i == 0 ? BrokenHour(now.AddHours(-2)) : now.AddHours(-2 - i).ToString("o")), ("wait_type", i => "W" + i)));

        var page = (ComponentBase)Activator.CreateInstance(pageType)!;
        NeutraliseRender(page);
        ComponentProbe.Inject(page, "HistoricalPerf", hps);
        ComponentProbe.SetField(page, "_selectedServer", "SRV");
        ComponentProbe.SetField(page, "_rangeDays", 7);
        await ComponentProbe.Call(page, "LoadData");

        _out.WriteLine($"G15: waitTypes={((System.Collections.ICollection)ComponentProbe.Field(page, "_waitTypes")!).Count} note={ComponentProbe.Field(page, "_historyNote")}");
        Assert.NotEmpty((System.Collections.IEnumerable)ComponentProbe.Field(page, "_waitTypes")!);
        Assert.Equal(CouldNotReadText, ComponentProbe.Field(page, "_historyNote"));
    }

    // G17 (the client report) is in Private/HistoryReadReportTrendTests: PerformanceReportComposer is full+private only.
}
