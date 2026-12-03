/* In the name of God, the Merciful, the Compassionate */

// ── alert-learning-L0 (2026-09-27): the "Alert fired:" line names the rule that fired ────────────
//
// WHY. The alert store overwrites basis_kind on every breach cycle, so once an alert has fired again
// no stored record says which rule sent its FIRST notification (the lane's stage A, finding F1). The
// fire line is written once, at that first fire, so it is the one place that can carry it. It reads
//
//     Alert fired: {AlertName} on {Server} ({Severity}) - value: {Value} - basis: {Basis}{Threshold}{DryRun}
//
// where {Basis} is the AlertBasisKind member name (the store's own basis_kind vocabulary, so a log line
// joins to a history row with no mapping) and {Threshold} is ", threshold: N" when that basis carries a
// threshold (fixed and learned) and empty when it does not.
//
// WHAT IS PINNED HERE: the STANDARD path (ObserveAndApplyAsync, then ApplyObservedValueAsync), one fact
// per basis it can produce, each driven through the real evaluator with dry run on, plus one pin run
// under de-DE for the threshold's culture. The special path's basis guard is
// SpecialAlertFireIsVisibleTests.SpecialCriticalTierFire_namesTheCriticalThresholdItCrossed.
//
// THE ORACLE IS THE STATE THE EVALUATOR BUILT, never a string typed here: after the first fire,
// Assert.Single(svc.ActiveAlerts) gives the AlertState, and the one fire line must equal the template
// filled from that state, its BasisKind and ThresholdValue included. The compiler already stops a
// caller from omitting the basis (the parameter is required). What it cannot stop is a caller passing
// the WRONG one - FiringBasis.Unknown(), a fresh FiringBasis.Fixed(0), the other branch's local - and
// that fails here. Each test also asserts the state's own BasisKind first, so a harness that stopped
// reaching its basis fails loudly instead of pinning a different one.
//
// THE SERILOG PIN exists because the two renderers disagree about an enum. The service writes its log
// through Serilog with {Message:lj}, which prints an enum property inside quotes; the
// Microsoft.Extensions.Logging formatter, which every other pin here captures through, prints it bare.
// Only a line rendered the way the service renders it can see that difference, so one pin goes through
// the real bridge (SerilogLoggerFactory) and the service's own message formatter.
//
// NOT PINNED, AND WHY. Unrecorded is unreachable on this path: every branch that sets a firing flag
// also sets the basis, so the Unknown() fallback never supplies a fire (and on the special path a fire
// needs a breached threshold). Re-fires write no line by design (first fire only), so the basis of a
// repeat notification is still recorded only in the store, which overwrites it. That residual is known.
//
// HARNESS: copied from AlertBaselineFenceDirectionTests (NewBaselineService, SeedStats, TrendingStats,
// Repoint, and the evaluator built in Connection_count_is_never_fired_by_a_learned_fence_or_a_trend),
// with its NullLogger swapped for a capturing one. Copied, not shared, so neither class's fixture can
// change the other's.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

// SQLTriage.Data declares a LogLevel of its own, so the bare name is ambiguous here.
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

public sealed class AlertFiredLineNamesItsBasisTests : IDisposable
{
    private const string Server = ".\\NEW2022";
    private const string DeviationQueryId = "pinned.deviation.series";

    private readonly string _dir;
    private readonly ITestOutputHelper _out;
    private liveQueriesCacheStore? _cache;

    /// <summary>Each pin writes the fire line it captured to the test output, so the rendered line
    /// can be read from the test results (the .trx) without re-running anything.</summary>
    public AlertFiredLineNamesItsBasisTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "fire-basis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _cache?.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly List<(string AlertId, string ServerName, double Value, DateTime SampledAt)> NoTrend = new();

    // ── one pin per basis the standard path can produce ─────────────────────────────

    /// <summary>
    /// The shipped connection_count alert at 81 percent crosses its fixed warning of 80. The line
    /// names FixedThreshold and the threshold that was crossed.
    /// </summary>
    [Fact]
    public async Task StandardFirstFire_onAFixedThreshold_namesFixedThresholdAndTheThresholdCrossed()
    {
        using var baseline = NewBaselineService(out var definitions);
        var alert = ConnectionCount(definitions);

        var log = new LevelCapturingLogger();
        var state = await FirstFireAsync(alert, definitions, baseline, 81, log);

        Assert.Equal("FixedThreshold", state.BasisKind);
        Assert.Equal(80, state.ThresholdValue);

        var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
        _out.WriteLine(fired);
        Assert.Equal(ExpectedFireLine(state), fired);
        Assert.EndsWith(" - value: 81 - basis: FixedThreshold, threshold: 80 [DRY RUN]", fired, StringComparison.Ordinal);
    }

    /// <summary>
    /// The shipped cpu_sql_usage alert (learning on, floor 60), an 8-day learned spread seeded, and a
    /// reading past the learned warning fence but below the fixed 80/90. The line names LearnedBaseline
    /// and the fence IN FORCE the state recorded, not the fixed threshold that did not fire. Re-homed from
    /// connection_count by lane service-first-U2 (E19): that alert ships canBaseline false and has no
    /// AdaptiveFloors row, so INV-B7 fails it closed and no seed can make it fire. The severity is
    /// Warning: a learned fire is never Critical (INV-B3, Q-b).
    /// </summary>
    [Fact]
    public async Task StandardFirstFire_onALearnedFence_namesLearnedBaselineAndTheFenceCrossed()
    {
        using var baseline = NewBaselineService(out var definitions);
        var alert = CpuSqlUsage(definitions);
        var (learned, reading) = LearnedFence();

        var log = new LevelCapturingLogger();
        var state = await FirstFireAsync(alert, definitions, baseline, reading, log, learned);

        Assert.Equal("LearnedBaseline", state.BasisKind);
        Assert.Equal("Warning", state.Severity);
        Assert.NotNull(state.ThresholdValue);
        Assert.True(reading > state.ThresholdValue!.Value, "HARNESS: the reading must be past the fence the state names");

        var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
        _out.WriteLine(fired);
        Assert.Equal(ExpectedFireLine(state), fired);
        Assert.Contains(" - basis: LearnedBaseline, threshold: ", fired, StringComparison.Ordinal);
    }

    /// <summary>
    /// A rising trend with no fence and no fixed breach, on cpu_sql_usage (re-homed from
    /// connection_count, E19): 70 percent rising 2 per hour reaches the fixed warning of 80 in 5 hours,
    /// inside the 24-hour horizon (INV-B4). A slope has no threshold, so the line names TrendAnomaly and
    /// prints no number for one. The severity is Warning (INV-B3).
    /// </summary>
    [Fact]
    public async Task StandardFirstFire_onATrend_namesTrendAnomalyAndNoThreshold()
    {
        using var baseline = NewBaselineService(out var definitions);
        var alert = CpuSqlUsage(definitions);
        const double afterRise = 70;   // past the 60 floor, short of the fixed 80

        var log = new LevelCapturingLogger();
        var state = await FirstFireAsync(alert, definitions, baseline, afterRise, log,
            TrendingStats("cpu_sql_usage", slopePerHour: +2));

        Assert.Equal("TrendAnomaly", state.BasisKind);
        Assert.Equal("Warning", state.Severity);
        Assert.Null(state.ThresholdValue);

        var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
        _out.WriteLine(fired);
        Assert.Equal(ExpectedFireLine(state), fired);
        Assert.EndsWith(" - basis: TrendAnomaly [DRY RUN]", fired, StringComparison.Ordinal);
    }

    /// <summary>
    /// The legacy percentage-off-a-baseline-average rule. No shipped alert uses it (all carry
    /// baselineDeviationPercent 0), so the alert is SYNTHETIC: no fixed threshold, no baselining,
    /// a 50 percent deviation limit, and twelve cached points of 10 in the window the evaluator
    /// averages. A reading of 20 is 100 percent off that average. The basis carries a percentage and
    /// an average, not a threshold, so the line prints none.
    /// </summary>
    [Fact]
    public async Task StandardFirstFire_onABaselineDeviation_namesBaselineDeviationAndNoThreshold()
    {
        using var baseline = NewBaselineService(out var definitions);
        var alert = new AlertDefinition
        {
            Id = "pinned_deviation_fire",
            Name = "Pinned Deviation Fire",
            Operator = "greater_than",
            Thresholds = new AlertThresholds(),   // no fixed threshold: only the deviation rule can fire it
            CanBaseline = false,                  // and no learned fence or trend
            BaselineDeviationPercent = 50,
            BaselineQueryId = DeviationQueryId,
        };

        var log = new LevelCapturingLogger();
        var state = await FirstFireAsync(alert, definitions, baseline: null, 20, log, seed: SeedDeviationWindowAsync);

        Assert.Equal("BaselineDeviation", state.BasisKind);
        Assert.Null(state.ThresholdValue);

        var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
        _out.WriteLine(fired);
        Assert.Equal(ExpectedFireLine(state), fired);
        Assert.EndsWith(" - value: 20 - basis: BaselineDeviation [DRY RUN]", fired, StringComparison.Ordinal);
    }

    /// <summary>
    /// The threshold prints in INVARIANT culture whatever the host's culture is (fix round 1,
    /// 2026-09-28). On a de-DE server a current-culture threshold would print "0,0999...", which
    /// does not read back as the stored number and splits in two for a comma-separated reader.
    /// Every other pin runs under the build box's own culture, where current and invariant print a
    /// double alike, so only a pin that switches culture can see the difference. Restored in finally.
    /// </summary>
    [Fact]
    public async Task StandardFirstFire_underAGermanCulture_printsTheThresholdWithAPoint()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            Assert.Equal("0,5", 0.5.ToString(CultureInfo.CurrentCulture));   // HARNESS: this culture really prints a comma

            using var baseline = NewBaselineService(out var definitions);
            var alert = CpuSqlUsage(definitions);
            var (learned, reading) = LearnedFence();

            var log = new LevelCapturingLogger();
            var state = await FirstFireAsync(alert, definitions, baseline, reading, log, learned);

            Assert.Equal("LearnedBaseline", state.BasisKind);
            Assert.NotNull(state.ThresholdValue);
            Assert.True(state.ThresholdValue!.Value != Math.Floor(state.ThresholdValue.Value),
                "HARNESS: an integral threshold prints alike in both cultures, so this pin would pass vacuously");

            var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
            _out.WriteLine(fired);
            // The threshold first: it is the part this pin exists for.
            Assert.Contains(", threshold: " + state.ThresholdValue!.Value.ToString(CultureInfo.InvariantCulture) + " [DRY RUN]",
                fired, StringComparison.Ordinal);
            Assert.Contains(" - value: " + state.LastValue.ToString(CultureInfo.InvariantCulture) + " - basis: ",
                fired, StringComparison.Ordinal);
            Assert.Equal(ExpectedFireLine(state), fired);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    // ── the production renderer ──────────────────────────────────────────────────────

    /// <summary>
    /// The learned-fence fire again, this time logged through the bridge the service uses
    /// (Serilog.Extensions.Logging) and rendered with the service's own message format,
    /// <c>{Message:lj}</c> (WindowsServiceHost). Serilog prints an ENUM property inside quotes under
    /// that format, so a helper that passed the enum instead of its name would ship
    /// <c>basis: "LearnedBaseline"</c>: a line that no longer joins to the store's basis_kind, and
    /// one every Microsoft.Extensions.Logging-captured pin above would still pass.
    /// </summary>
    [Fact]
    public async Task TheServiceLogRenderer_printsTheBasisUnquoted()
    {
        using var baseline = NewBaselineService(out var definitions);
        var alert = CpuSqlUsage(definitions);
        var (learned, reading) = LearnedFence();

        var sink = new CapturingSerilogSink();
        using var serilog = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(sink)
            .CreateLogger();
        using var factory = new Serilog.Extensions.Logging.SerilogLoggerFactory(serilog);

        var state = await FirstFireAsync(alert, definitions, baseline, reading,
            factory.CreateLogger<AlertEvaluationService>(), learned);

        Assert.Equal("LearnedBaseline", state.BasisKind);

        var fired = Assert.Single(sink.Rendered(Serilog.Events.LogEventLevel.Warning).Where(IsFireLine));
        _out.WriteLine(fired);
        Assert.Equal(ExpectedFireLine(state), fired);
        Assert.Contains(" - basis: LearnedBaseline, threshold: ", fired, StringComparison.Ordinal);
        Assert.DoesNotContain("\"", fired, StringComparison.Ordinal);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────

    private static bool IsFireLine(string text) =>
        text.StartsWith("Alert fired:", StringComparison.Ordinal);

    /// <summary>The fire line as the STATE says it should read. Invariant culture because that is
    /// what Microsoft.Extensions.Logging formats its arguments with.</summary>
    private static string ExpectedFireLine(AlertState state) =>
        string.Format(CultureInfo.InvariantCulture,
            "Alert fired: {0} on {1} ({2}) - value: {3} - basis: {4}{5} [DRY RUN]",
            state.AlertName, LogAnon.S(state.ServerName), state.Severity, state.LastValue,
            state.BasisKind,
            state.ThresholdValue is double t ? ", threshold: " + t.ToString(CultureInfo.InvariantCulture) : "");

    /// <summary>
    /// Runs ONE observation through the real standard path, dry run on, against a cache store of its
    /// own, and returns the state it built. The oracle is that state: an alert that did not fire leaves
    /// ActiveAlerts empty and this fails, so no claim about a fire line can pass vacuously.
    /// </summary>
    private async Task<AlertState> FirstFireAsync(
        AlertDefinition alert, AlertDefinitionService definitions, AlertBaselineService? baseline, double value,
        ILogger<AlertEvaluationService> logger, BaselineStats? stats = null,
        Func<liveQueriesCacheStore, Task>? seed = null)
    {
        if (stats != null)
        {
            Assert.NotNull(baseline);
            SeedStats(baseline!, alert.Id, Server, stats);
        }

        var cache = new liveQueriesCacheStore();
        try
        {
            Repoint(cache, Path.Combine(_dir, "eval-" + Guid.NewGuid().ToString("N") + ".db"));
            if (seed != null) await seed(cache);

            using var svc = new AlertEvaluationService(
                logger,
                definitions,
                new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
                new AlertingService(NullLogger<AlertingService>.Instance),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new ToastBroadcast(),
                new NotificationChannelService(NullLogger<NotificationChannelService>.Instance,
                    new AlertTemplateService(NullLogger<AlertTemplateService>.Instance)),
                cache,
                null!,
                baseline,
                evalFailureStorePath: Path.Combine(_dir, "eval-failures-" + Guid.NewGuid().ToString("N") + ".json"))
            { DryRun = true };

            await svc.ObserveAndApplyAsync(alert, Server, value, DateTime.UtcNow);
            return Assert.Single(svc.ActiveAlerts);
        }
        finally
        {
            cache.Dispose();
        }
    }

    /// <summary>The shipped connection_count definition, its fixed thresholds asserted before any
    /// test relies on them.</summary>
    private static AlertDefinition ConnectionCount(AlertDefinitionService definitions)
    {
        var alert = definitions.GetAlert("connection_count");
        Assert.NotNull(alert);
        Assert.Equal("greater_than", alert!.Operator);
        Assert.Equal(80, alert.Thresholds.Warning);
        Assert.Equal(90, alert.Thresholds.Critical);
        return alert;
    }

    /// <summary>The shipped cpu_sql_usage definition (a TABLED id: AdaptiveFloors has it at 60), its
    /// fixed thresholds and learning flag asserted before any test relies on them (E19, lane
    /// service-first-U2).</summary>
    private static AlertDefinition CpuSqlUsage(AlertDefinitionService definitions)
    {
        var alert = definitions.GetAlert("cpu_sql_usage");
        Assert.NotNull(alert);
        Assert.Equal("greater_than", alert!.Operator);
        Assert.Equal(80, alert.Thresholds.Warning);
        Assert.Equal(90, alert.Thresholds.Critical);
        Assert.True(alert.CanBaseline, "HARNESS: cpu_sql_usage ships canBaseline true");
        Assert.Equal(60, AdaptiveFloors.For("cpu_sql_usage")?.Value);
        return alert;
    }

    /// <summary>A cpu_sql_usage spread of 55 to 62 percent over 8 days (the INV-B5 span, first sample to
    /// last), whose learned WARNING fence lies above the 60 floor and below the fixed 80, and a reading
    /// between the fence in force and 80. The three harness conditions are asserted, not assumed.</summary>
    private static (BaselineStats Stats, double Reading) LearnedFence()
    {
        var samples = new List<double>();
        foreach (var v in new[] { 55, 57, 59, 62, 55, 57, 59, 62, 55, 57, 59, 62 })
            samples.Add(v);
        samples.Sort();
        var learned = AlertBaselineService.ComputeStats("cpu_sql_usage", Server, samples, NoTrend,
            firstSampleUtc: DateTime.UtcNow.AddDays(-8), lastSampleUtc: DateTime.UtcNow);
        Assert.True(learned.Iqr > 0, "HARNESS: without spread there is no learned fence to cross");
        var (fence, _) = AlertBaselineService.SelectFences(learned, "greater_than");
        Assert.True(fence is > 60 and < 80, $"HARNESS: the learned warning fence ({fence}) must lie between the 60 floor and the fixed 80");

        const double reading = 72;
        Assert.True(reading > Math.Max(fence!.Value, 60) && reading < 80,
            "HARNESS: the reading must be past the fence in force and short of the fixed warning");
        return (learned, reading);
    }

    /// <summary>Twelve points of 10 inside the window the evaluator averages (now-1h-7d to now-1h).
    /// The store's write pump returns before its transaction commits, so the seed is read back and
    /// counted before the evaluator runs.</summary>
    private static async Task SeedDeviationWindowAsync(liveQueriesCacheStore cache)
    {
        var now = DateTime.UtcNow;
        var points = Enumerable.Range(0, 12)
            .Select(i => new TimeSeriesPoint { Time = now.AddHours(-2 - i), Series = "", Value = 10 })
            .ToList();
        await cache.UpsertTimeSeriesAsync(DeviationQueryId, Server, points, now);

        var to = now.AddHours(-1);
        var from = to.AddDays(-7);
        var seeded = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            seeded = (await cache.GetTimeSeriesAsync(DeviationQueryId, Server, from, to)).Count;
            if (seeded >= points.Count) break;
            await Task.Delay(25);
        }
        Assert.Equal(points.Count, seeded);   // HARNESS: the seed reached the store the evaluator reads
    }

    /// <summary>
    /// Copies the SHIPPED alert definitions into this test's own directory and builds a real
    /// AlertBaselineService over them (as AlertBaselineFenceDirectionTests does).
    /// </summary>
    private AlertBaselineService NewBaselineService(out AlertDefinitionService definitions)
    {
        var shipped = ShippedConfig.Path("alert-definitions.json");
        var local = Path.Combine(_dir, "alert-definitions.json");
        File.Copy(shipped, local);

        definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, local);

        var settings = new UserSettingsService(Path.Combine(_dir, "user-settings.json"));
        settings.SetAlertBaselineEnabled(true);
        settings.SetAlertBaselinePerServer(true);

        _cache = new liveQueriesCacheStore();

        return new AlertBaselineService(
            NullLogger<AlertBaselineService>.Instance,
            definitions,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            _cache,
            settings);
    }

    /// <summary>Writes a stats row straight into the service's in-memory cache, using the
    /// service's OWN key function rather than a copy of its format.</summary>
    private static void SeedStats(AlertBaselineService svc, string alertId, string server, BaselineStats stats)
    {
        var key = (string)typeof(AlertBaselineService)
            .GetMethod("Key", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { alertId, server })!;

        var dict = (ConcurrentDictionary<string, BaselineStats>)typeof(AlertBaselineService)
            .GetField("_stats", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(svc)!;

        dict[key] = stats;
    }

    /// <summary>A fresh, well-fitted trend row with an 8-day span (INV-B4, INV-B5): 40 trend samples
    /// (gate 20), R-squared 0.9 (gate 0.3), span 192 h (gate 168 h). No spread, so no learned fence.</summary>
    private static BaselineStats TrendingStats(string alertId, double slopePerHour) => new()
    {
        AlertId = alertId,
        ServerName = Server,
        SampleCount = 40,
        P50 = 60,
        TrendSlopePerHour = slopePerHour,
        TrendSampleCount = 40,
        TrendRSquared = 0.9,
        SpanHours = 192,
        LastComputed = DateTime.UtcNow,   // a trend is read only while its window overlaps now
        IsTrendWarning = true,
        IsTrendCritical = true
    };

    private static void Repoint(liveQueriesCacheStore cache, string dbPath)
    {
        typeof(liveQueriesCacheStore).GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cache, "Data Source=" + dbPath + ";Mode=ReadWriteCreate;");
        typeof(liveQueriesCacheStore).GetMethod("InitializeSchema", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cache, null);
    }

    /// <summary>Captures level AND rendered text through Microsoft.Extensions.Logging's own
    /// formatter (a copy of the one in SpecialAlertFireIsVisibleTests, not shared).</summary>
    private sealed class LevelCapturingLogger : ILogger<AlertEvaluationService>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }

        public List<string> At(LogLevel level)
        {
            lock (_lines) return _lines.Where(l => l.Level == level).Select(l => l.Text).ToList();
        }

        private sealed class Scope : IDisposable
        {
            public static readonly Scope Instance = new();
            public void Dispose() { }
        }
    }

    /// <summary>Keeps Serilog's events and renders each with the service's own message format,
    /// <c>{Message:lj}</c> (WindowsServiceHost's outputTemplate, less the timestamp and level).</summary>
    private sealed class CapturingSerilogSink : Serilog.Core.ILogEventSink
    {
        private static readonly Serilog.Formatting.Display.MessageTemplateTextFormatter Formatter =
            new Serilog.Formatting.Display.MessageTemplateTextFormatter("{Message:lj}", null);

        private readonly List<Serilog.Events.LogEvent> _events = new();

        public void Emit(Serilog.Events.LogEvent logEvent)
        {
            lock (_events) _events.Add(logEvent);
        }

        public List<string> Rendered(Serilog.Events.LogEventLevel level)
        {
            lock (_events)
                return _events.Where(e => e.Level == level).Select(Render).ToList();
        }

        private static string Render(Serilog.Events.LogEvent e)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            Formatter.Format(e, writer);
            return writer.ToString();
        }
    }
}
