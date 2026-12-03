/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Cli;
using SQLTriage.Data;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane collector-cadence-and-report, the collection report (brief section 5; rows R1-R13, H6, K2). ONE builder
/// (<see cref="CollectionReportBuilder"/>) behind the command line and the /scheduler-health button. Each test builds a
/// scratch install folder (config\, Config\, stores) under the temp folder and reads the report the builder makes of it.
/// </summary>
public sealed class CollectionReportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crt-" + Guid.NewGuid().ToString("N"));
    private string Install => Path.Combine(_root, "install");
    private string OutDir => Path.Combine(_root, "out");

    /// <summary>R4: four planted server-name shapes: a named instance, an FQDN, an IP with a port, and the local dot.</summary>
    internal static readonly string[] PlantedNames = { @"PLANTHOST01\PLANTINST", "plantdb.corp-planted.example", "10.77.66.55,14333", "." };

    public CollectionReportTests()
    {
        Directory.CreateDirectory(Path.Combine(Install, "config"));
        Directory.CreateDirectory(Path.Combine(Install, "Config"));
        Directory.CreateDirectory(OutDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void WriteServers(params (string Names, bool Enabled)[] records)
    {
        var array = new JsonArray(records.Select(r => (JsonNode)new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString(),
            ["ServerNames"] = r.Names,
            ["IsEnabled"] = r.Enabled,
            ["Database"] = "PlantedDatabase",
            ["Username"] = "planted_login",
            ["Password"] = "planted-password-value",
        }).ToArray());
        File.WriteAllText(Path.Combine(Install, "Config", "server-connections.json"), array.ToJsonString());
    }

    private JsonObject Report() => CollectionReportBuilder.ForInstall(Install, new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc));

    private static JsonObject Collector(JsonObject report, string name) =>
        report["collectors"]!.AsArray().Select(n => n!.AsObject()).Single(c => (string?)c["name"] == name);

    [Fact]
    public void The_report_has_the_schema_keys_and_reserves_the_own_impact_slot()
    {
        var report = Report();
        Assert.Equal(CollectionReportBuilder.Schema, (string?)report["schema"]);
        foreach (var key in new[] { "generatedUtc", "build", "mode", "collectors", "alerts", "stores", "servers", "ownImpact" })
            Assert.True(report.ContainsKey(key), key);
        Assert.Equal("cli", (string?)report["mode"]);
        // C1-15 step 2: this is the command line (ForInstall), which opens no store.
        Assert.Equal(CollectionReportBuilder.NotAvailableFromCli, (string?)report["ownImpact"]!["status"]);
        Assert.True((bool)report["ownImpact"]!["floor"]!);
        Assert.Empty(report["ownImpact"]!["servers"]!.AsArray());
        Assert.Equal(CollectorCadenceRegistry.All.Count, report["collectors"]!.AsArray().Count);
    }

    /// <summary>R4 + R7: every planted name is replaced by a srv- token; no name, database, login or password reaches the
    /// file, and the tokens of two reports differ (a salt per report).</summary>
    [Fact]
    public void Server_names_are_tokens_and_nothing_else_of_a_connection_is_written()
    {
        WriteServers((PlantedNames[0] + "\n" + PlantedNames[1], true), (PlantedNames[2], true), (PlantedNames[3], false));
        var json = CollectionReportBuilder.ToJson(Report());
        foreach (var needle in new[] { "PLANTHOST01", "PLANTINST", "plantdb", "corp-planted", "10.77.66.55", "PlantedDatabase", "planted_login", "planted-password-value", _root })
            Assert.DoesNotContain(needle, json, StringComparison.OrdinalIgnoreCase);

        var servers = JsonNode.Parse(json)!["servers"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(4, servers.Count);
        Assert.All(servers, s => Assert.Matches("^srv-[0-9a-f]{8}$", (string)s["token"]!));
        Assert.Equal(1, servers.Count(s => !(bool)s["enabled"]! && (int)s["declaredCollectors"]! == 0));   // G-10: declared, not "enabled"
        Assert.All(servers, s => Assert.False(s.ContainsKey("collectors")));

        var again = Report()["servers"]!.AsArray().Select(n => (string)n!["token"]!).ToList();
        Assert.NotEqual(servers.Select(s => (string)s["token"]!).ToList(), again);
    }

    /// <summary>R8: no config folder at all still writes a report: each input says absent, collectors show the shipped
    /// defaults, and a cadence only a running host knows says so.</summary>
    [Fact]
    public void An_install_with_no_config_reports_absent_inputs_and_the_shipped_defaults()
    {
        Directory.Delete(Path.Combine(Install, "config"), recursive: true);
        var report = Report();
        Assert.All(report["inputs"]!.AsArray(), i => Assert.Equal("absent", (string?)i!["status"]));
        var deadlock = Collector(report, "Deadlock read (system_health)");
        Assert.Equal(3600, (int)deadlock["defaultSeconds"]!);
        Assert.False((bool)deadlock["overridden"]!);
        Assert.Equal(3600, (int)deadlock["effectiveSeconds"]!);   // K4r-3: the collector's own static reader, here at no config
        Assert.Equal("shipped default", (string?)deadlock["source"]);
        Assert.Equal(43200, (int)Collector(report, "Code Hotspots capture")["defaultSeconds"]!);
        Assert.Equal(60, (int)Collector(report, "Health metrics")["defaultSeconds"]!);
        Assert.Equal(86400, (int)Collector(report, "Consolidation telemetry sample")["defaultSeconds"]!);
        Assert.Empty(report["alerts"]!.AsArray());
    }

    /// <summary>K2 + H6: a client's own value is flagged overridden with the shipped default beside it; a capture interval
    /// at or over the retention is warned.</summary>
    [Fact]
    public void A_clients_value_is_flagged_and_an_interval_over_the_retention_is_warned()
    {
        File.WriteAllText(Path.Combine(Install, "config", "appsettings.json"),
            "{\"CodeHotspots\": {\"CaptureIntervalMinutes\": 2880, \"RetentionHours\": 24}, \"HealthMetrics\": {\"CollectSeconds\": \"abc\"}}");
        var report = Report();
        var hot = Collector(report, "Code Hotspots capture");
        Assert.True((bool)hot["overridden"]!);
        Assert.Equal(172800, (int)hot["configuredSeconds"]!);
        Assert.Equal(43200, (int)hot["defaultSeconds"]!);
        Assert.Equal("interval >= retention", (string?)hot["warning"]);
        var health = Collector(report, "Health metrics");
        Assert.False((bool)health["overridden"]!, "a value that is not a number reads as the default (K3)");
        Assert.Null(health["configuredSeconds"]);
        Assert.Equal("read", (string?)report["inputs"]![0]!["status"]);
    }

    /// <summary>R10: an alert id SQLTriage never shipped is custom-n; a shipped one keeps its id and carries its shipped frequency.</summary>
    [Fact]
    public void An_operator_alert_id_is_not_written()
    {
        var root = JsonNode.Parse(AlertDefinitionMigrator.ReadShippedDefaults()!)!.AsObject();
        root["alerts"]!.AsArray().Add(new JsonObject { ["id"] = "acme_secret_payroll_check", ["enabled"] = true, ["frequencySeconds"] = 120 });
        File.WriteAllText(Path.Combine(Install, "config", "alert-definitions.json"), root.ToJsonString());
        var json = CollectionReportBuilder.ToJson(Report());
        Assert.DoesNotContain("acme_secret_payroll_check", json, StringComparison.Ordinal);
        var alerts = JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject()).ToList();
        var custom = alerts.Single(a => (string?)a["id"] == "custom-1");
        Assert.Null(custom["shippedFrequencySeconds"]);
        var job = alerts.Single(a => (string?)a["id"] == "job_duration_unusual");
        Assert.Equal(21600, (int)job["shippedFrequencySeconds"]!);
        Assert.Equal(4.0, (double)job["runsPerDay"]!);
    }

    /// <summary>R5, R12, R13: a registered store is stat'ed (size, -wal size) and never opened; a missing one is absent;
    /// another .db is other-n; the report writes nothing into the install.</summary>
    [Fact]
    public void Stores_are_stated_by_size_only()
    {
        File.WriteAllBytes(Path.Combine(Install, "blocking-history.db"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(Install, "blocking-history.db-wal"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(Install, "acme-private-notes.db"), new byte[10]);
        using (File.Open(Path.Combine(Install, "blocking-history.db"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var before = Listing(Install);
            var stores = Report()["stores"]!.AsArray().Select(n => n!.AsObject()).ToList();
            Assert.Equal(before, Listing(Install));

            var blocking = stores.Single(s => (string?)s["file"] == "blocking-history.db");
            Assert.Equal(4096, (long)blocking["bytes"]!);
            Assert.Equal(1024, (long)blocking["walBytes"]!);
            Assert.Null(blocking["note"]);
            var absent = stores.Single(s => (string?)s["file"] == "code-hotspots-cache.db");
            Assert.Null(absent["bytes"]);
            Assert.Equal("absent", (string?)absent["note"]);
            Assert.Contains(stores, s => (string?)s["file"] == "other-1");
            Assert.DoesNotContain(stores, s => ((string?)s["file"] ?? "").Contains("acme", StringComparison.Ordinal));
            Assert.Equal(SqliteCipherHelper.RuledStoreNames.Count + 1, stores.Count);
        }
    }

    private void WriteAppsettings(string json) => File.WriteAllText(Path.Combine(Install, "config", "appsettings.json"), json);

    /// <summary>K4r-1 (gate G-3): a value under the reader's floor is NOT an override. The row carries the raw value, the
    /// fixed note, and the default the reader really runs at.</summary>
    [Fact]
    public void A_value_under_the_floor_is_named_ignored_and_runs_at_the_default()
    {
        WriteAppsettings("{\"HealthMetrics\": {\"CollectSeconds\": 5}, \"Blocking\": {\"DeadlockReadMinutes\": 2}}");
        var report = Report();
        var health = Collector(report, "Health metrics");
        Assert.False((bool)health["overridden"]!);
        Assert.Equal(5, (int)health["configuredSeconds"]!);
        Assert.Equal(60, (int)health["effectiveSeconds"]!);
        Assert.StartsWith(CollectionReportBuilder.IgnoredBelowFloor, (string?)health["note"]);
        var deadlock = Collector(report, "Deadlock read (system_health)");
        Assert.False((bool)deadlock["overridden"]!);
        Assert.Equal(120, (int)deadlock["configuredSeconds"]!);
        Assert.Equal(3600, (int)deadlock["effectiveSeconds"]!);
        Assert.StartsWith(CollectionReportBuilder.IgnoredBelowFloor, (string?)deadlock["note"]);
    }

    /// <summary>K4r-2 (gate G-3): a value outside a clamp runs at the clamped value; it is an override only when that
    /// differs from the default. K4r-3: the stored consolidation cadence is the one thing the command line cannot see.</summary>
    [Theory]
    [InlineData("5000", 300000, 86400, false)]
    [InlineData("0", 0, 300, true)]
    [InlineData("60", 3600, 3600, true)]
    public void A_clamped_value_runs_at_the_clamp(string minutes, int configured, int effective, bool overridden)
    {
        WriteAppsettings("{\"Consolidation\": {\"CadenceMinutes\": " + minutes + "}}");
        var row = Collector(Report(), "Consolidation telemetry sample");
        Assert.Equal(configured, (int)row["configuredSeconds"]!);
        Assert.Equal(effective, (int)row["effectiveSeconds"]!);
        Assert.Equal(overridden, (bool)row["overridden"]!);
        Assert.False(((string?)row["note"] ?? "").StartsWith(CollectionReportBuilder.IgnoredBelowFloor, StringComparison.Ordinal));
        Assert.Equal(CollectionReportBuilder.NotAvailableFromCli, (string?)row["storedCadence"]);
    }

    /// <summary>K4r-3 (gate G-3): every declaration with a configuration key names a static reader, and at no configuration
    /// it reads the declared default; so the command line fills effectiveSeconds for every row, and "not available from CLI"
    /// is left only for the consolidation page's stored cadence.</summary>
    [Fact]
    public void Every_keyed_declaration_has_a_static_reader()
    {
        foreach (var e in CollectorCadenceRegistry.All.Where(e => e.Cadence.ConfigKey.Length > 0))
            Assert.True(CollectorCadenceRegistry.Configured(e, null) == TimeSpan.FromSeconds(e.Cadence.DefaultSeconds),
                $"{e.Type.Name} \"{e.Cadence.Name}\": ConfiguredReader {e.Cadence.ConfiguredReader ?? "(none)"} does not read the declared default {e.Cadence.DefaultSeconds} s");
        WriteAppsettings("{\"HealthMetrics\": {\"CollectSeconds\": 90}}");
        var rows = Report()["collectors"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.All(rows, r => Assert.NotNull(r["effectiveSeconds"]));
        Assert.All(rows, r => Assert.NotEqual(CollectionReportBuilder.NotAvailableFromCli, (string?)r["source"]));
        Assert.Equal(90, (int)Collector(Report(), "Health metrics")["effectiveSeconds"]!);
    }

    /// <summary>R14 (gate G-1): an installed cadenceTier is free text, so one that is not a tier SQLTriage ships is written
    /// as "custom", on a custom alert and on a shipped one alike; a shipped tier name is written as it is.</summary>
    [Fact]
    public void A_tier_that_is_not_a_shipped_tier_name_is_written_as_custom()
    {
        var root = JsonNode.Parse(AlertDefinitionMigrator.ReadShippedDefaults()!)!.AsObject();
        var alerts = root["alerts"]!.AsArray();
        alerts.Add(new JsonObject { ["id"] = "acme_check", ["enabled"] = true, ["frequencySeconds"] = 120, ["cadenceTier"] = "TIER-on-PLANTHOST01" });
        alerts.Select(n => n!.AsObject()).Single(a => (string?)a["id"] == "filegroup_space")["cadenceTier"] = "tier-plantdb.corp-planted.example";
        File.WriteAllText(Path.Combine(Install, "config", "alert-definitions.json"), root.ToJsonString());
        var json = CollectionReportBuilder.ToJson(Report());
        foreach (var needle in new[] { "PLANTHOST01", "plantdb", "corp-planted", "TIER-on" })
            Assert.DoesNotContain(needle, json, StringComparison.OrdinalIgnoreCase);
        var rows = JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(CollectionReportBuilder.CustomTier, (string?)rows.Single(a => (string?)a["id"] == "custom-1")["cadenceTier"]);
        Assert.Equal(CollectionReportBuilder.CustomTier, (string?)rows.Single(a => (string?)a["id"] == "filegroup_space")["cadenceTier"]);
        Assert.Equal(AlertCadence.Hygiene, (string?)rows.Single(a => (string?)a["id"] == "job_duration_unusual")["cadenceTier"]);
    }

    /// <summary>Gate G-6: the client's file carries no internal wording: no backtick, no census, no queue item, no lab date.</summary>
    [Fact]
    public void The_collector_notes_carry_no_internal_wording()
    {
        var json = CollectionReportBuilder.ToJson(Report());
        foreach (var needle in new[] { "`", "\\u0060", "census", "queue/", "Measured 20", "the old 20 s" })
            Assert.DoesNotContain(needle, json, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gate G-13: the button's path (ForHost) on a provider holding the running configuration and two real
    /// collectors: the mode is this host's, a collector present reads its running cadence as "this host's setting" (G-10),
    /// and one absent says it is not running here.</summary>
    [Fact]
    public void The_host_report_reads_the_running_collectors()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HealthMetrics:CollectSeconds"] = "90", ["Blocking:CollectSeconds"] = "600", ["Blocking:DeadlockReadMinutes"] = "5",
        }).Build();
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_root, "sc.json"));
        using var health = new HealthMetricsCollectorService(NullLogger<HealthMetricsCollectorService>.Instance, manager,
            new HealthCheckService(new NullDbConnectionFactory()), configuration);
        using var history = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_root, "bh.db"));
        using var blocking = new BlockingForensicsService(NullLogger<BlockingForensicsService>.Instance, manager, history, configuration);
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration).AddSingleton(health).AddSingleton(blocking)
            .BuildServiceProvider();

        var report = CollectionReportBuilder.ForHost(services, new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(HostRole.IsHeadlessHost ? "service" : "desktop", (string?)report["mode"]);
        var h = Collector(report, "Health metrics");
        // C2-18: built with no definitions service, the community gate fails closed, so the collector stands down there.
        Assert.Equal(ProductBuildProfile.IsCommunity ? CollectionReportBuilder.StandsDownHere : CollectionReportBuilder.ThisHostsSetting,
            (string?)h["source"]);
        Assert.Equal(90, (int)h["effectiveSeconds"]!);
        Assert.True((bool)h["overridden"]!);
        var d = Collector(report, "Deadlock read (system_health)");
        Assert.Equal(600, (int)d["effectiveSeconds"]!);   // K6: the 10-minute tick bounds the 5-minute read
        Assert.True((bool)d["overridden"]!);
        var hot = Collector(report, "Code Hotspots capture");
        Assert.Equal("not running in this host", (string?)hot["source"]);
        Assert.Null(hot["effectiveSeconds"]);
        Assert.Null(Collector(report, "Consolidation telemetry sample")["storedCadence"]);
    }

    // ── Part G (lane service-heavy-collectors-cadence-and-history-size): ownImpact and the standing-down text ──────────

    private static readonly DateTime Generated = new(2026, 11, 24, 14, 30, 0, DateTimeKind.Utc);

    private HistoricalPerformanceService Store(string name) =>
        new(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_root, name));

    private CollectionReportBuilder.Inputs HostInputs(IReadOnlyList<CollectionReportBuilder.ServerRow> servers, object? store) =>
        new("desktop", Install, null, null, "running host", servers, new[] { new CollectionReportBuilder.InputFile("running configuration", "read") },
            t => t == typeof(HistoricalPerformanceService) ? store : null, Generated);

    /// <summary>C1-15 step 3, C2-15: the host path with one finished hour stored: status measured, the server's token equals
    /// its token in the servers section (one salt per report), the figures and the state are the row's, and no statement
    /// text, server name or database name reaches the file.</summary>
    [Fact]
    public void The_host_report_carries_own_impact_with_the_servers_tokens_and_no_statement_text()
    {
        using var store = Store("gh.db");
        var top3 = OwnImpactMath.Top3Json(new[] { new OwnImpactTopStatement("0x1A2B", "SELECT planted_statement_text FROM PlantedDatabase", 45000, 1440, 99) });
        Assert.True(store.WriteOwnImpactHour(new OwnImpactHourRow(PlantedNames[0], new DateTime(2026, 11, 24, 13, 0, 0, DateTimeKind.Utc),
            OwnImpactMath.Measured, "service 4242", 360, 3600, false, OwnImpactMath.StateSlowed, 200000, 216000, 230000, 1200, 3480000, 3600000,
            12345678, 900000, 4000, 2048, 5, 6, top3, 4)));
        var servers = new[] { new CollectionReportBuilder.ServerRow(PlantedNames[0], true), new CollectionReportBuilder.ServerRow(PlantedNames[1], true) };

        var json = CollectionReportBuilder.ToJson(CollectionReportBuilder.Build(HostInputs(servers, store)));
        foreach (var needle in new[] { "planted_statement_text", "PlantedDatabase", "PLANTHOST01", "PLANTINST", "plantdb" })
            Assert.DoesNotContain(needle, json, StringComparison.OrdinalIgnoreCase);
        var report = JsonNode.Parse(json)!.AsObject();
        var own = report["ownImpact"]!.AsObject();
        Assert.Equal(OwnImpactMath.Measured, (string?)own["status"]);
        Assert.True((bool)own["floor"]!);
        Assert.Equal(5, (int)own["ceilingPercent"]!);
        Assert.Equal(1, (int)own["minMachinePercent"]!);
        Assert.True((bool)own["slowAtCeiling"]!);
        var rows = own["servers"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(2, rows.Count);
        var tokens = report["servers"]!.AsArray().Select(n => (string)n!["token"]!).ToList();
        Assert.Equal(tokens, rows.Select(r => (string)r["token"]!).ToList());

        var measured = rows[0];
        Assert.Equal("service 4242", (string?)measured["measuredBy"]);
        Assert.Equal(OwnImpactMath.StateSlowed, (string?)measured["state"]);
        var hour = measured["lastHour"]!.AsObject();
        Assert.Equal("2026-11-24T13:00:00Z", (string?)hour["hourUtc"]);
        Assert.Equal(6.207, (double)hour["sharePercent"]!);
        Assert.Equal(1.5, (double)hour["machinePercent"]!);
        Assert.Equal(216000, (long)hour["computerCpuMs"]!);
        Assert.Equal(3480000, (long)hour["serverProcessCpuMs"]!);
        Assert.Equal(3600, (int)hour["coveredSeconds"]!);
        Assert.False((bool)hour["partial"]!);
        Assert.Equal(1, (int)measured["lastDay"]!["hours"]!);
        var top = Assert.Single(measured["top3"]!.AsArray())!.AsObject();
        Assert.Equal(new[] { "hash", "cpuMs", "execs" }, top.Select(p => p.Key).ToArray());
        Assert.Equal("0x1A2B", (string?)top["hash"]);

        Assert.Equal("no row in the last 24 hours", (string?)rows[1]["lastHour"]!["status"]);
    }

    /// <summary>C2-15: no row of the last 24 hours for any enabled server is "not measured by this host"; a store that cannot
    /// be read says "could not read", never 0% (C1-10).</summary>
    [Fact]
    public void The_host_report_says_not_measured_by_this_host_and_could_not_read_never_zero()
    {
        using var store = Store("empty.db");
        var servers = new[] { new CollectionReportBuilder.ServerRow("SRV01", true) };
        var own = CollectionReportBuilder.Build(HostInputs(servers, store))["ownImpact"]!.AsObject();
        Assert.Equal(CollectionReportBuilder.NotMeasuredByThisHost, (string?)own["status"]);

        var unread = CollectionReportBuilder.Build(HostInputs(servers, null))["ownImpact"]!.AsObject();
        Assert.Equal("could not read", (string?)unread["status"]);   // FR-5: a failed store read is never "not measured by this host"
        var row = Assert.Single(unread["servers"]!.AsArray())!.AsObject();
        Assert.Equal("could not read", (string?)row["lastHour"]!["status"]);
        Assert.DoesNotContain("sharePercent", CollectionReportBuilder.ToJson(unread), StringComparison.Ordinal);
    }

    /// <summary>C2-18 rows S17c and S17f: a collector present in this host whose gate is closed (here the community switch,
    /// through its seam) is written "standing down in this host" with runsPerDay null; with its gate open it is "this host's
    /// setting" with its runs a day.</summary>
    [Fact]
    public void S17c_a_collector_whose_gate_is_closed_stands_down_in_this_host()
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_root, "sc.json"));
        using var store = Store("gate.db");
        foreach (var (community, source, runs) in new[] { (true, CollectionReportBuilder.StandsDownHere, (double?)null), (false, CollectionReportBuilder.ThisHostsSetting, 8640.0) })
        {
            using var collector = new OwnImpactCollectorService(NullLogger<OwnImpactCollectorService>.Instance, manager, store) { CommunityBuildForTests = community };
            using var services = new ServiceCollection().AddSingleton(collector).BuildServiceProvider();
            var row = Collector(CollectionReportBuilder.ForHost(services, Generated), "Own impact sample");
            Assert.Equal(source, (string?)row["source"]);
            Assert.Equal(10, (int)row["effectiveSeconds"]!);
            Assert.Equal(runs, (double?)row["runsPerDay"]);
        }
    }

    /// <summary>A collector type with no gate member (FR-2 gave the alert engine and the baseline service one, so no declared
    /// collector is left without it; this stands in for the next one).</summary>
    private sealed class NoGateCollector
    {
        public TimeSpan LiveTickInterval => TimeSpan.FromSeconds(30);
    }

    /// <summary>C2-18 row S17f, repointed by FR-2: a collector type with no MayRunNow member keeps today's text (GateOpen reads
    /// null).</summary>
    [Fact]
    public void S17f_a_collector_with_no_gate_member_keeps_its_text()
    {
        var entry = new CollectorCadenceRegistry.Entry(typeof(NoGateCollector), CollectorCadenceRegistry.All[0].Cadence);
        Assert.Null(entry.Type.GetProperty("MayRunNow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
        Assert.Null(CollectorCadenceRegistry.GateOpen(entry, new NoGateCollector()));
        Assert.Null(CollectorCadenceRegistry.GateOpen(entry, null));
    }

    private CollectionReportBuilder.Inputs EngineInputs(Func<Type, object?>? resolve) =>
        new("desktop", Install, null,
            new[] { new CollectionReportBuilder.AlertRow("filegroup_space", true, 300, null), new CollectionReportBuilder.AlertRow("my_own_alert", true, 600, null) },
            "running host", Array.Empty<CollectionReportBuilder.ServerRow>(), new[] { new CollectionReportBuilder.InputFile("running configuration", "read") },
            resolve, Generated);

    /// <summary>FR-2 rows S17j and S17k: the host holds the alert engine and the baseline service. With their gate closed (the
    /// community switch undecided, through the seam) every alerts[] row and both collector rows read "standing down in this
    /// host" with runsPerDay null; with the gate open every row is as today.</summary>
    [Fact]
    public void S17j_S17k_the_alert_rows_follow_the_engines_gate()
    {
        using var scratch = new U3EngineHarness(new SQLTriage.Data.Models.AlertGlobalDefaults());
        var cache = (SQLTriage.Data.Caching.liveQueriesCacheStore)typeof(U3EngineHarness)
            .GetField("_cache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(scratch)!;
        using var baseline = new AlertBaselineService(NullLogger<AlertBaselineService>.Instance, scratch.Definitions, scratch.Connections, cache,
            new UserSettingsService(Path.Combine(_root, "user-settings.json")));
        object? Resolve(Type t) => t == typeof(AlertEvaluationService) ? scratch.Engine : t == typeof(AlertBaselineService) ? baseline : null;

        foreach (var community in new[] { true, false })
        {
            scratch.Engine.CommunityBuildForTests = community;
            baseline.CommunityBuildForTests = community;
            var report = CollectionReportBuilder.Build(EngineInputs(Resolve));
            var alerts = report["alerts"]!.AsArray().Select(n => n!.AsObject()).ToList();
            Assert.Equal(2, alerts.Count);
            foreach (var a in alerts)
            {
                if (community) Assert.Null(a["runsPerDay"]);
                else Assert.NotNull(a["runsPerDay"]);
                Assert.Equal(community ? CollectionReportBuilder.StandsDownHere : "running host", (string?)a["source"]);
            }
            foreach (var name in new[] { "Alert engine base tick", "Alert baseline recompute" })
            {
                var row = Collector(report, name);
                Assert.Equal(community ? CollectionReportBuilder.StandsDownHere : CollectionReportBuilder.ThisHostsSetting, (string?)row["source"]);
                if (community) Assert.Null(row["runsPerDay"]);
                else Assert.NotNull(row["runsPerDay"]);
            }
        }
    }

    /// <summary>FR-2 row S17l: the command line (no running host) and a host that cannot resolve the engine keep today's alert
    /// rows: the source given and the runs a day from each alert's frequency.</summary>
    [Fact]
    public void S17l_the_command_line_and_a_host_without_the_engine_keep_the_alert_rows()
    {
        foreach (var resolve in new Func<Type, object?>?[] { null, _ => null })
        {
            var alerts = CollectionReportBuilder.Build(EngineInputs(resolve))["alerts"]!.AsArray().Select(n => n!.AsObject()).ToList();
            Assert.Equal(2, alerts.Count);
            Assert.All(alerts, a => Assert.Equal("running host", (string?)a["source"]));
            Assert.Equal(144.0, (double?)alerts.Single(a => (string?)a["id"] == "custom-1")["runsPerDay"]);
        }
    }

    internal static List<string> Listing(string folder) =>
        Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => File.Exists(p)
                ? $"{Path.GetRelativePath(folder, p)}|{new FileInfo(p).Length}|{File.GetLastWriteTimeUtc(p).Ticks}"
                : Path.GetRelativePath(folder, p) + "|dir")
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
}
