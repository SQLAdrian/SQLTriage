/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Capacity;

namespace SQLTriage.Tests;

/// <summary>
/// Lane collector-cadence-and-report, shape rows K1-K4 and H1-H6 (Adrian 2026-11-17, "Stricter"; CC1, CC2, CC4). The new
/// defaults reach an upgraded install that never set the key (K1); a client's own value is kept, the old default included
/// (K2); a value that is not a number reads as the new default and the service still starts (K3); a value under a reader's
/// floor reads as its default, or is clamped where the ruling says clamp (K4). The ruled defaults are pinned here by value:
/// the census (CollectorCadenceCensusTests) ties each declaration to its reader, this class ties the readers to the ruling.
/// </summary>
public sealed class CollectorCadenceDefaultsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ccd-" + Guid.NewGuid().ToString("N"));
    public CollectorCadenceDefaultsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ } }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static IConfiguration ConfigOrNone(string key, string? value) => value is null ? Config() : Config((key, value));

    private HealthMetricsCollectorService Health(IConfiguration configuration) =>
        new(NullLogger<HealthMetricsCollectorService>.Instance,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "sc.json")),
            new HealthCheckService(new NullDbConnectionFactory()),
            configuration);

    private CodeHotspotsCacheService Hotspots(IConfiguration configuration) =>
        new(NullLogger<CodeHotspotsCacheService>.Instance, Path.Combine(_dir, $"hot-{Guid.NewGuid():N}.db"), null, configuration);

    // ── C4: HealthMetrics:CollectSeconds ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 60)]     // K1: absent, the shipped appsettings.json holds no such key
    [InlineData("20", 20)]     // K2: the old default, written in by a client, is the client's
    [InlineData("abc", 60)]    // K3
    [InlineData("5m", 60)]     // K3
    [InlineData("9", 60)]      // K4: under 10 reads as the default (was 20)
    [InlineData("90", 90)]
    public void Health_metrics_reads_its_key(string? value, int seconds)
    {
        using var svc = Health(ConfigOrNone("HealthMetrics:CollectSeconds", value));
        Assert.Equal(TimeSpan.FromSeconds(seconds), svc.LiveTickInterval);
    }

    // ── Lane resource-history-capture, rows K1-K3: ResourceHistory:CpuReadMinutes ────────────────────────────

    [Theory]
    [InlineData(null, 60)]     // K1: absent
    [InlineData("", 60)]       // K1: empty
    [InlineData("abc", 60)]    // K1: not a number
    [InlineData("5m", 60)]     // K1
    [InlineData("4", 60)]      // K2: under 5 reads as the default
    [InlineData("0", 60)]      // K2
    [InlineData("-30", 60)]    // K2
    [InlineData("5", 5)]       // the floor itself is a client's value
    [InlineData("45", 45)]     // a client's value is kept
    [InlineData("240", 240)]
    [InlineData("241", 240)]   // K3: over 240 reads as 240 (the ring holds 256 minutes)
    [InlineData("1440", 240)]  // K3
    public void Cpu_history_reads_its_key(string? value, int minutes)
    {
        var configuration = ConfigOrNone("ResourceHistory:CpuReadMinutes", value);
        Assert.Equal(TimeSpan.FromMinutes(minutes), ResourceHistoryCollectorService.ConfiguredCpuReadInterval(configuration));
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db"));
        using var svc = new ResourceHistoryCollectorService(NullLogger<ResourceHistoryCollectorService>.Instance,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "sc.json")),
            store, configuration);
        // Step 4c (lane live-timeline-drive-capture-4c): the loop's tick is the DRIVE period (5 minutes by default); the
        // CPU cadence runs at its own member, a whole number of ticks (every K row here is a multiple of 5).
        Assert.Equal(TimeSpan.FromMinutes(ResourceHistoryCollectorService.DefaultDriveSampleMinutes), svc.LiveTickInterval);
        Assert.Equal(TimeSpan.FromMinutes(minutes), svc.CpuReadInterval);
        store.Dispose();
    }

    // ── Lane live-timeline-drive-capture-4c, row S19: ResourceHistory:DriveSampleMinutes ───────────────────────────────

    [Theory]
    [InlineData(null, 5)]      // absent
    [InlineData("", 5)]        // empty
    [InlineData("abc", 5)]     // not a number
    [InlineData("5m", 5)]
    [InlineData("0", 5)]       // under the floor reads as the default
    [InlineData("-5", 5)]
    [InlineData("4", 5)]       // the floor is the default itself until the measured cost rules a lower one (C2-14)
    [InlineData("5", 5)]
    [InlineData("30", 30)]     // a client's value is kept
    [InlineData("60", 60)]
    [InlineData("61", 60)]     // over 60 reads as 60
    [InlineData("1440", 60)]
    public void Drive_history_reads_its_key(string? value, int minutes)
    {
        var configuration = ConfigOrNone("ResourceHistory:DriveSampleMinutes", value);
        Assert.Equal(TimeSpan.FromMinutes(minutes), ResourceHistoryCollectorService.ConfiguredDriveSampleInterval(configuration));
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db"));
        using var svc = new ResourceHistoryCollectorService(NullLogger<ResourceHistoryCollectorService>.Instance,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "sc.json")),
            store, configuration);
        Assert.Equal(TimeSpan.FromMinutes(minutes), svc.LiveTickInterval);   // the running tick is the configured drive period
        Assert.Equal(TimeSpan.FromMinutes(60), svc.CpuReadInterval);         // 60 is a whole number of every tick above
        store.Dispose();
    }

    // ── Lane service-heavy-collectors-cadence-and-history-size, Part G, rows K1-K4: OwnImpact:SampleSeconds (M2, C2-14) ──

    [Theory]
    [InlineData(null, 10)]     // K1: absent (Config/appsettings.json holds no such key, C1-14)
    [InlineData("", 10)]       // K1: empty
    [InlineData("abc", 10)]    // K1: not a number
    [InlineData("10s", 10)]    // K1
    [InlineData("4", 10)]      // K2: under the floor of 5 reads as the default
    [InlineData("0", 10)]      // K2
    [InlineData("-10", 10)]    // K2
    [InlineData("5", 5)]       // the floor itself is a client's value
    [InlineData("60", 60)]     // a client's value is kept
    [InlineData("300", 300)]
    [InlineData("301", 300)]   // K3: over 300 reads as 300 (11 windows of 300 s fill the 3300 s bar)
    [InlineData("3600", 300)]  // K3
    public void Own_impact_reads_its_key(string? value, int seconds)
    {
        var configuration = ConfigOrNone("OwnImpact:SampleSeconds", value);
        Assert.Equal(TimeSpan.FromSeconds(seconds), OwnImpactCollectorService.ConfiguredSampleInterval(configuration));
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db"));
        using var svc = new OwnImpactCollectorService(NullLogger<OwnImpactCollectorService>.Instance,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "sc.json")),
            store, configuration);
        Assert.Equal(TimeSpan.FromSeconds(seconds), svc.LiveTickInterval);   // K4: the running cadence is the configured one
        store.Dispose();
    }

    // ── C2 / C2r: CodeHotspots ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 720)]
    [InlineData("5", 5)]       // K2
    [InlineData("abc", 720)]   // K3
    [InlineData("0", 720)]     // K4: 0 or less reads as the default
    [InlineData("-1", 720)]
    [InlineData("90", 90)]
    public void Code_hotspots_capture_interval_reads_its_key(string? value, int minutes)
    {
        using var svc = Hotspots(ConfigOrNone("CodeHotspots:CaptureIntervalMinutes", value));
        Assert.Equal(TimeSpan.FromMinutes(minutes), svc.LiveTickInterval);
        Assert.Equal(TimeSpan.FromMinutes(minutes) / 2, svc.MinCaptureSpacing);
    }

    [Theory]
    [InlineData(null, 36)]
    [InlineData("24", 24)]     // K2
    [InlineData("5m", 36)]     // K3
    [InlineData("0", 36)]      // K4
    [InlineData("48", 48)]
    public void Code_hotspots_retention_reads_its_key(string? value, int hours)
    {
        using var svc = Hotspots(ConfigOrNone("CodeHotspots:RetentionHours", value));
        Assert.Equal(TimeSpan.FromHours(hours), svc.Retention);
    }

    /// <summary>H1: a fresh install captures at start and then every 12 h; the 6 h spacing (H3) only skips a WRITE within
    /// 6 h of the newest stored snapshot, and the page reads the capture times it shows from the store.</summary>
    [Fact]
    public void The_capture_times_the_page_shows_are_the_stored_pair_newest_first()
    {
        using var svc = Hotspots(Config());
        Assert.Equal(TimeSpan.FromHours(12), svc.CaptureInterval);
        Assert.Equal(TimeSpan.FromHours(6), svc.MinCaptureSpacing);
        Assert.Empty(svc.LatestCaptureTimes("H1"));

        var t0 = DateTimeOffset.UtcNow.AddHours(-13);
        svc.InsertTestCapture("H1", t0.ToUnixTimeMilliseconds(), new[] { Row(10) }).Should().Be(1);
        Assert.Single(svc.LatestCaptureTimes("H1"));
        svc.InsertTestCapture("H1", t0.AddHours(5).ToUnixTimeMilliseconds(), new[] { Row(11) })
            .Should().Be(0, "H3: a capture inside 6 h of the newest snapshot writes nothing");
        svc.InsertTestCapture("H1", t0.AddHours(12).ToUnixTimeMilliseconds(), new[] { Row(20) }).Should().Be(1);

        var times = svc.LatestCaptureTimes("H1");
        Assert.Equal(2, times.Count);
        Assert.Equal(TimeSpan.FromHours(12), times[0] - times[1]);
    }

    private static CodeHotspotsCacheService.TestSnapshotRow Row(long execs) =>
        new("0xAB", 0, 100, 5, "db", 1, "dbo.p", "SELECT 1", execs, execs * 1000, 10, 0);

    // ── C3: Consolidation:CadenceMinutes ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 1440)]
    [InlineData("60", 60)]     // K2: the old hourly default, set by a client
    [InlineData("abc", 1440)]  // K3
    [InlineData("0", 5)]       // CC1: clamped 5..1440
    [InlineData("5000", 1440)]
    public void Consolidation_reads_its_key_clamped(string? value, int minutes)
    {
        Assert.Equal(minutes, ConsolidationCollector.ConfiguredCadenceMinutes(ConfigOrNone("Consolidation:CadenceMinutes", value)));
    }

    private sealed class LockedModel : IConsolidationModelProvider
    {
        public ConsolidationModel? Current => null;
        public bool IsUnlocked => false;
        public bool IsLicensed => false;
    }

    /// <summary>Gate G-4 (CC1's order, on the REAL constructor): a cadence saved on the page (store key cadence_minutes)
    /// wins, then Consolidation:CadenceMinutes, then the daily default. A scratch store; the collector is not enabled, so
    /// it never samples.</summary>
    [Theory]
    [InlineData("60", null, 60)]   // (a) the key, nothing stored
    [InlineData("60", "30", 30)]   // (b) the stored cadence wins over the key
    [InlineData(null, null, 1440)] // (c) neither: daily
    public void Consolidation_constructor_takes_the_stored_cadence_then_the_key_then_daily(string? key, string? stored, int minutes)
    {
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, Path.Combine(_dir, $"ch-{Guid.NewGuid():N}.db"));
        if (stored is not null) store.SetConfig("cadence_minutes", stored);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, "sc.json"));
        using var collector = new ConsolidationCollector(NullLogger<ConsolidationCollector>.Instance,
            new ConsolidationAnalysisService(manager, NullLogger<ConsolidationAnalysisService>.Instance), store, new LockedModel(),
            configuration: ConfigOrNone("Consolidation:CadenceMinutes", key));
        Assert.False(collector.IsEnabled);
        Assert.Equal(minutes, collector.CadenceMinutes);
        Assert.Equal(TimeSpan.FromMinutes(minutes), collector.CadenceInterval);
    }

    /// <summary>Gate G-12: the engineering doc's diagram names the daily default, not the old hourly cadence (a text
    /// tripwire on docs/ENGINEERING.md).</summary>
    [Fact]
    public void The_engineering_doc_names_the_daily_consolidation_cadence()
    {
        var doc = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "docs", "ENGINEERING.md"));
        Assert.Contains("ConsolidationCollector (daily by default,", doc);
        Assert.DoesNotContain("ConsolidationCollector (hourly", doc);
    }

    [Theory]
    [InlineData(1440, "daily")]
    [InlineData(360, "every 6 h")]
    [InlineData(45, "every 45 min")]
    public void Consolidation_cadence_reads_as_a_person_says_it(int minutes, string text)
    {
        Assert.Equal(text, ConsolidationCollector.DescribeCadence(minutes));
    }

    // ── the unchanged collectors moved to ConfigInt (CC2): a value that is not a number no longer stops start ──

    [Fact]
    public void Every_declared_reader_starts_when_its_value_is_not_a_number()
    {
        using var wait = new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance, 30,
            Config(("WaitStats:SnapshotIntervalSeconds", "5m")), Path.Combine(_dir, "ws.db"));
        Assert.Equal(TimeSpan.FromSeconds(MetricRetentionOptionsDefault()), Data.Caching.MetricRetentionOptions
            .FromConfiguration(Config(("MetricRetention:CollectSeconds", "5m"))).CollectInterval);
        using var health = Health(Config(("HealthMetrics:CollectSeconds", "5m")));
        using var hot = Hotspots(Config(("CodeHotspots:CaptureIntervalMinutes", "5m"), ("CodeHotspots:RetentionHours", "abc")));
        Assert.Equal(TimeSpan.FromHours(12), hot.LiveTickInterval);
    }

    private static int MetricRetentionOptionsDefault() => Data.Caching.MetricRetentionOptions.DefaultCollectSeconds;
}
