/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE COLLECTION REPORT (lane collector-cadence-and-report, 2026-11-19; schema <see cref="Schema"/>). ONE JSON file that
    /// says what SQLTriage collects unattended, how often, and how big its history stores are, so a client can send it
    /// without sending anything about their estate. Built here for both callers: the command line
    /// (<c>SQLTriage.exe --collection-report --out &lt;file&gt;</c>, <see cref="ForInstall"/>) and the "Download collection
    /// report" button on /scheduler-health (<see cref="ForHost"/>).
    ///
    /// <para><b>INVARIANTS.</b> (1) The collectors come from <see cref="CollectorCadenceRegistry"/>, the declarations
    /// CollectorCadenceCensusTests holds to the code. (2) Server names are tokens (<c>srv-</c> and 8 hex digits of a
    /// SHA-256 under a random salt made for this report, so tokens do not match across two reports; ownImpact uses the same
    /// salt, so one server has one token in both sections); no server, host, database, login, connection-string field or
    /// install path is written. An alert id SQLTriage never shipped is <c>custom-&lt;n&gt;</c>; a store file the registry
    /// does not name is <c>other-&lt;n&gt;</c>. (3) The stores section only stat's a history store (size, -wal size, last
    /// write), never opens it; ownImpact, in a running host only, reads the hour rows through that host's own
    /// HistoricalPerformanceService. (4) The command line reads its files by path and
    /// writes nothing but its output; a value only a running host knows says "not available from CLI".</para>
    ///
    /// <para>Guards: CollectionReportTests (R1-R13), CollectionReportCommandTests.</para>
    /// </summary>
    public static class CollectionReportBuilder
    {
        public const string Schema = "sqltriage-collection-report/1";
        internal const string NotAvailableFromCli = "not available from CLI";

        /// <summary>K4r-1: the fixed note on a row whose configured value the collector's reader ignores because it is under
        /// the reader's floor.</summary>
        internal const string IgnoredBelowFloor = "ignored: below the floor";

        /// <summary>G-10: the source word of a row read from the running host's collector.</summary>
        internal const string ThisHostsSetting = "this host's setting";

        /// <summary>C2-18 (sweep 2026-11-23, A1-dev#9): the source word of a collector whose instance exists in this host and
        /// whose gate is closed here (the desktop deferring to the service, or the community switch off); its runsPerDay is
        /// null. Tests: CollectionReportTests.S17c_a_collector_whose_gate_is_closed_stands_down_in_this_host.</summary>
        internal const string StandsDownHere = "standing down in this host";

        /// <summary>C2-15: ownImpact's status when the store holds no row of the last 24 hours for any enabled server.</summary>
        internal const string NotMeasuredByThisHost = "not measured by this host";

        /// <summary>C1-10, FR-5: ownImpact's status, and a server's lastHour status, when the store read failed (never 0%).</summary>
        internal const string CouldNotReadStatus = "could not read";

        /// <summary>G-1, R14: the word written for an installed cadenceTier that is not a tier SQLTriage ships (free text,
        /// which could carry a server name).</summary>
        internal const string CustomTier = "custom";

        /// <summary>One input file and what became of it: "read", "absent" or "unreadable".</summary>
        public sealed record InputFile(string File, string Status);

        /// <summary>One alert as the report sees it.</summary>
        public sealed record AlertRow(string Id, bool Enabled, int FrequencySeconds, string? CadenceTier);

        /// <summary>One server name and whether its connection is enabled.</summary>
        public sealed record ServerRow(string Name, bool Enabled);

        /// <summary>Everything one report is built from.</summary>
        public sealed record Inputs(
            string Mode,
            string InstallDir,
            IConfiguration? Configuration,
            IReadOnlyList<AlertRow>? Alerts,
            string AlertsSource,
            IReadOnlyList<ServerRow> Servers,
            IReadOnlyList<InputFile> InputFiles,
            Func<Type, object?>? Resolve,
            DateTime GeneratedUtc);

        // ── The command line: the install's files, by path ────────────────────────────────────────────────

        /// <summary>The report of the install at <paramref name="installDir"/>, read from its files by path
        /// (config\appsettings.json, config\alert-definitions.json, Config\server-connections.json). Writes nothing.</summary>
        public static JsonObject ForInstall(string installDir, DateTime generatedUtc)
        {
            var files = new List<InputFile>();

            IConfiguration? configuration = null;
            var appsettings = Path.Combine(installDir, "config", "appsettings.json");
            var appsettingsStatus = "absent";
            if (File.Exists(appsettings))
            {
                try
                {
                    configuration = new ConfigurationBuilder().AddJsonFile(appsettings, optional: false, reloadOnChange: false).Build();
                    appsettingsStatus = "read";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or JsonException)
                {
                    appsettingsStatus = "unreadable";
                }
            }
            files.Add(new InputFile("config/appsettings.json", appsettingsStatus));

            List<AlertRow>? alerts = null;
            var alertsPath = Path.Combine(installDir, "config", "alert-definitions.json");
            var alertsStatus = "absent";
            if (File.Exists(alertsPath))
            {
                try
                {
                    alerts = AlertsFromJson(File.ReadAllText(alertsPath));
                    alertsStatus = "read";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    alertsStatus = "unreadable";
                }
            }
            files.Add(new InputFile("config/alert-definitions.json", alertsStatus));

            var servers = new List<ServerRow>();
            var serversPath = Path.Combine(installDir, "Config", "server-connections.json");
            var serversStatus = "absent";
            if (File.Exists(serversPath))
            {
                try
                {
                    servers = ServersFromJson(File.ReadAllText(serversPath));
                    serversStatus = "read";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    serversStatus = "unreadable";
                }
            }
            files.Add(new InputFile("config/server-connections.json", serversStatus));

            return Build(new Inputs("cli", installDir, configuration, alerts, "config file", servers, files, null, generatedUtc));
        }

        /// <summary>The alerts of an alert-definitions.json text: id, enabled, frequencySeconds and cadenceTier only.</summary>
        internal static List<AlertRow> AlertsFromJson(string json)
        {
            var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var rows = new List<AlertRow>();
            if (root?["alerts"] is not JsonArray array) return rows;
            foreach (var node in array.OfType<JsonObject>())
            {
                var id = node["id"]?.GetValue<string>() ?? "";
                var enabled = node["enabled"] is JsonValue e && e.TryGetValue<bool>(out var en) ? en : true;
                var frequency = node["frequencySeconds"] is JsonValue f && f.TryGetValue<int>(out var fs) ? fs : new AlertDefinition().FrequencySeconds;
                var tier = node["cadenceTier"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null;
                rows.Add(new AlertRow(id, enabled, frequency, tier));
            }
            return rows;
        }

        /// <summary>The server names of a server-connections.json text (its ServerNames lists, split the way
        /// <see cref="ServerConnection.GetServerList"/> splits them) and each record's IsEnabled. Nothing else is read.</summary>
        internal static List<ServerRow> ServersFromJson(string json)
        {
            var rows = new List<ServerRow>();
            if (JsonNode.Parse(json) is not JsonArray array) return rows;
            foreach (var node in array.OfType<JsonObject>())
            {
                var names = node["ServerNames"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : "";
                var enabled = node["IsEnabled"] is JsonValue e && e.TryGetValue<bool>(out var en) ? en : true;
                foreach (var server in new ServerConnection { ServerNames = names }.GetServerList())
                    rows.Add(new ServerRow(server, enabled));
            }
            return rows;
        }

        // ── The button: the running host ──────────────────────────────────────────────────────────────────

        /// <summary>The report of THIS running host (R6, R11): the running configuration, the alert definitions the engine
        /// holds, the servers it works on, and each collector's running cadence read from its live instance.</summary>
        public static JsonObject ForHost(IServiceProvider services, DateTime generatedUtc)
        {
            var configuration = services.GetService<IConfiguration>();
            var alerts = services.GetService<AlertDefinitionService>()?.GetAllAlerts()
                .Select(a => new AlertRow(a.Id, a.Enabled, a.FrequencySeconds, a.CadenceTier)).ToList();
            var servers = new List<ServerRow>();
            var manager = services.GetService<ServerConnectionManager>();
            if (manager != null)
                foreach (var conn in manager.GetConnections())
                    foreach (var server in conn.GetServerList())
                        servers.Add(new ServerRow(server, conn.IsEnabled));
            var mode = HostRole.IsHeadlessHost ? "service" : "desktop";
            var files = new List<InputFile> { new("running configuration", "read") };
            return Build(new Inputs(mode, AppContext.BaseDirectory, configuration, alerts, "running host", servers, files,
                t => services.GetService(t), generatedUtc));
        }

        // ── The one builder ───────────────────────────────────────────────────────────────────────────────

        public static JsonObject Build(Inputs inputs)
        {
            // C1-15: ONE salt per report, so a server's token in ownImpact equals its token in servers.
            var salt = RandomNumberGenerator.GetBytes(16);
            var report = new JsonObject
            {
                ["schema"] = Schema,
                ["generatedUtc"] = inputs.GeneratedUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["build"] = BuildInfo(inputs.InstallDir),
                ["mode"] = inputs.Mode,
                ["inputs"] = new JsonArray(inputs.InputFiles.Select(f => (JsonNode)new JsonObject { ["file"] = f.File, ["status"] = f.Status }).ToArray()),
                ["collectors"] = Collectors(inputs),
                ["alerts"] = Alerts(inputs),
                ["stores"] = Stores(inputs.InstallDir),
                ["servers"] = Servers(inputs, salt),
                ["ownImpact"] = OwnImpact(inputs, salt),
                ["notes"] = new JsonArray(
                    "Server tokens are made with a salt chosen for this report: tokens do not match across two reports.",
                    "History stores are listed by file size only; no store was opened."),
            };
            return report;
        }

        private static JsonObject BuildInfo(string installDir)
        {
            string? version = null; long? buildNumber = null;
            try
            {
                var path = Path.Combine(installDir, "Config", "version.json");
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String) version = v.GetString();
                    if (doc.RootElement.TryGetProperty("buildNumber", out var b) && b.TryGetInt64(out var n)) buildNumber = n;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* the build block stays empty */ }
            return new JsonObject { ["version"] = version, ["buildNumber"] = buildNumber };
        }

        private static bool IsConfigurationKey(string key) => key.Length > 0 && !key.Contains(".db:", StringComparison.Ordinal);

        private static JsonArray Collectors(Inputs inputs)
        {
            var rows = new JsonArray();
            var cli = inputs.Resolve is null;
            foreach (var entry in CollectorCadenceRegistry.All)
            {
                var c = entry.Cadence;
                // K4r-3: what the collector's own static reader makes of this configuration (its floor, clamp and fallback).
                var configured = CollectorCadenceRegistry.Configured(entry, inputs.Configuration);
                int? configuredSeconds = null;
                var overridden = false;
                string? ignored = null;
                if (IsConfigurationKey(c.ConfigKey) && inputs.Configuration?[c.ConfigKey] is not null)
                {
                    var value = ConfigInt.Read(inputs.Configuration, c.ConfigKey, c.DefaultValue, out var unreadable);
                    if (!unreadable)
                    {
                        configuredSeconds = value * (int)c.Unit;
                        // K2, K4r-1, K4r-2: overridden only when the client's value changes what the reader runs at, against
                        // the same configuration holding the default; a value the reader throws away is named, never flagged.
                        var atDefault = CollectorCadenceRegistry.Configured(entry, WithValue(inputs.Configuration, c.ConfigKey, c.DefaultValue));
                        if (configured is { } got && atDefault is { } baseline)
                        {
                            overridden = got != baseline;
                            if (value < c.DefaultValue && got == baseline) ignored = IgnoredBelowFloor;
                        }
                    }
                }

                int? effectiveSeconds;
                string source;
                var standsDown = false;
                if (!cli)
                {
                    var instance = inputs.Resolve!(entry.Type);
                    var running = CollectorCadenceRegistry.Running(entry, instance);
                    effectiveSeconds = running is { } r ? (int)Math.Round(r.TotalSeconds) : null;
                    // C2-18: a collector present here whose gate is closed stands down; one with no gate member keeps its text.
                    standsDown = running is not null && CollectorCadenceRegistry.GateOpen(entry, instance) == false;
                    source = running is null ? "not running in this host" : standsDown ? StandsDownHere : ThisHostsSetting;
                }
                else if (configured is { } fromReader)
                {
                    effectiveSeconds = (int)Math.Round(fromReader.TotalSeconds);
                    source = inputs.Configuration is null ? "shipped default" : "config file";
                }
                else if (c.ConfigKey.Length == 0)
                {
                    effectiveSeconds = c.DefaultSeconds;
                    source = "constant";
                }
                else
                {
                    effectiveSeconds = null;
                    source = NotAvailableFromCli;
                }

                var row = new JsonObject
                {
                    ["name"] = c.Name,
                    ["type"] = entry.Type.Name,
                    ["costClass"] = c.CostClass.ToString(),
                    ["configKey"] = c.ConfigKey,
                    ["defaultSeconds"] = c.DefaultSeconds,
                    ["configuredSeconds"] = configuredSeconds,
                    ["effectiveSeconds"] = effectiveSeconds,
                    ["overridden"] = overridden,
                    ["runsPerDay"] = !standsDown && effectiveSeconds is > 0 ? Math.Round(86400.0 / effectiveSeconds.Value, 2) : (double?)null,
                    ["source"] = source,
                };
                var note = ignored is null ? c.Note : c.Note is null ? ignored : ignored + ". " + c.Note;
                if (note is not null) row["note"] = note;
                // K4r-3: a cadence saved on the consolidation page lives in its store, which the command line never opens.
                if (cli && entry.Type == typeof(Capacity.ConsolidationCollector)) row["storedCadence"] = NotAvailableFromCli;
                // The MeasureItem (an internal queue file name) stays in the declaration for the census; the client's file
                // carries the cost class only.
                // H6: a capture interval at or over the retention never keeps two snapshots, so there is never a Delta.
                if (entry.Type == typeof(CodeHotspotsCacheService))
                {
                    var (interval, retention) = CodeHotspotsCacheService.ReadSettings(inputs.Configuration);
                    if (interval >= retention) row["warning"] = "interval >= retention";
                }
                rows.Add(row);
            }
            return rows;
        }

        /// <summary><paramref name="configuration"/> with <paramref name="key"/> set to <paramref name="value"/> and every
        /// other key unchanged: the reader's result at the default, beside the client's.</summary>
        private static IConfiguration WithValue(IConfiguration? configuration, string key, int value)
        {
            var builder = new ConfigurationBuilder();
            if (configuration is not null) builder.AddConfiguration(configuration);
            return builder.AddInMemoryCollection(new Dictionary<string, string?> { [key] = value.ToString(CultureInfo.InvariantCulture) }).Build();
        }

        private static JsonArray Alerts(Inputs inputs)
        {
            var rows = new JsonArray();
            if (inputs.Alerts is null) return rows;
            var shipped = ShippedFrequencies();
            var standsDown = AlertEngineStandsDown(inputs);
            var custom = 0;
            foreach (var a in inputs.Alerts)
            {
                var isShipped = shipped.TryGetValue(a.Id, out var shippedFrequency);
                var id = isShipped ? a.Id : $"custom-{++custom}";   // R10: an operator's own alert id is not written
                var effective = AlertEvaluationService.EffectiveFrequencySeconds(new AlertDefinition { Id = a.Id, FrequencySeconds = a.FrequencySeconds });
                rows.Add(new JsonObject
                {
                    ["id"] = id,
                    ["enabled"] = a.Enabled,
                    ["frequencySeconds"] = a.FrequencySeconds,
                    // G-1, R14: a tier SQLTriage ships is written by name; any other text (an operator's own) is "custom".
                    ["cadenceTier"] = a.CadenceTier is null ? null : AlertCadence.TryGetPeriod(a.CadenceTier, out _) ? a.CadenceTier.Trim() : CustomTier,
                    ["runsPerDay"] = !standsDown && effective > 0 ? Math.Round(86400.0 / effective, 2) : (double?)null,
                    ["shippedFrequencySeconds"] = isShipped ? shippedFrequency : null,
                    ["source"] = standsDown ? StandsDownHere : inputs.AlertsSource,
                });
            }
            return rows;
        }

        /// <summary>FR-2 (C2-18's class, rows S17j-S17l): true when this host holds the alert engine and its gate
        /// (AlertEvaluationService.MayRunNow, read by <see cref="CollectorCadenceRegistry.GateOpen"/>) is closed here; every
        /// alerts[] row then reads "standing down in this host" with runsPerDay null. The command line (no Resolve) and a host
        /// without the engine keep today's text. Tests: CollectionReportTests.S17j_*, S17k_*, S17l_*.</summary>
        private static bool AlertEngineStandsDown(Inputs inputs)
        {
            if (inputs.Resolve is null) return false;
            var entry = CollectorCadenceRegistry.All.FirstOrDefault(e => e.Type == typeof(AlertEvaluationService));
            return entry is not null && CollectorCadenceRegistry.GateOpen(entry, inputs.Resolve(typeof(AlertEvaluationService))) == false;
        }

        /// <summary>Each shipped alert id and its shipped frequencySeconds, from the copy embedded in this build.</summary>
        private static Dictionary<string, int?> ShippedFrequencies()
        {
            var map = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
            var text = AlertDefinitionMigrator.ReadShippedDefaults();
            if (text is null) return map;
            foreach (var a in AlertsFromJson(text)) map[a.Id] = a.FrequencySeconds;
            return map;
        }

        /// <summary>R5, R12, R13: every store the registry names (SqliteCipherHelper.RuledStoreNames, at the path its own
        /// opener uses), then any other *.db beside them as other-&lt;n&gt;. File-system stat only; a store is never opened.</summary>
        private static JsonArray Stores(string installDir)
        {
            var rows = new JsonArray();
            var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in SqliteCipherHelper.RuledStoreNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                var path = SqliteCipherHelper.StorePathAtStart(installDir, name);
                named.Add(Path.GetFullPath(path));
                rows.Add(StoreRow(name, path));
            }
            var other = 0;
            foreach (var folder in new[] { installDir, Path.Combine(installDir, "Data"), Path.Combine(installDir, "Data", "Caching") })
            {
                IEnumerable<string> found;
                try { found = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.db", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList() : Array.Empty<string>(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var file in found)
                {
                    if (named.Contains(Path.GetFullPath(file))) continue;
                    rows.Add(StoreRow($"other-{++other}", file));
                }
            }
            return rows;
        }

        private static JsonObject StoreRow(string name, string path)
        {
            var row = new JsonObject { ["file"] = name };
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    row["bytes"] = null;
                    row["walBytes"] = null;
                    row["lastWriteUtc"] = null;
                    row["note"] = "absent";
                    return row;
                }
                var wal = new FileInfo(path + "-wal");
                row["bytes"] = info.Length;
                row["walBytes"] = wal.Exists ? wal.Length : 0;
                row["lastWriteUtc"] = info.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
            {
                row["bytes"] = null;
                row["walBytes"] = null;
                row["lastWriteUtc"] = null;
                row["note"] = "unreadable";   // R13: a fixed word, never the exception's text
            }
            return row;
        }

        private static JsonArray Servers(Inputs inputs, byte[] salt)
        {
            var collectorTypes = CollectorCadenceRegistry.All.Select(e => e.Type).Distinct().Count();
            var rows = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in inputs.Servers)
            {
                var token = Token(salt, s.Name);
                if (!seen.Add(token + (s.Enabled ? "|1" : "|0"))) continue;
                rows.Add(new JsonObject
                {
                    ["token"] = token,
                    ["enabled"] = s.Enabled,
                    ["declaredCollectors"] = s.Enabled ? collectorTypes : 0,
                });
            }
            return rows;
        }

        /// <summary>
        /// Part G, section 5 as C2-15 (with C1-15 and SB-11): SQLTriage's own impact per enabled server, read from the running
        /// host's store through OwnImpactView (TryGetOwnImpactHours), so a desktop that stands down reports the service's rows.
        /// Every share is a floor (<c>floor: true</c>). Server names are the SAME tokens as the servers section (one salt per
        /// report). No statement text is written (it can carry database names): top3 holds hash, CPU ms and runs only. The
        /// command line opens no store: its status is "not available from CLI". Tests: CollectionReportTests.
        /// </summary>
        private static JsonObject OwnImpact(Inputs inputs, byte[] salt)
        {
            var settings = new JsonObject
            {
                ["status"] = NotAvailableFromCli,
                ["floor"] = true,
                ["ceilingPercent"] = OwnImpactGovernor.ConfiguredCeilingPercent(inputs.Configuration),
                ["minMachinePercent"] = OwnImpactGovernor.ConfiguredMinMachinePercent(inputs.Configuration),
                ["slowAtCeiling"] = OwnImpactGovernor.ConfiguredSlowAtCeiling(inputs.Configuration),
            };
            var servers = new JsonArray();
            settings["servers"] = servers;
            if (inputs.Resolve is null) return settings;

            var store = inputs.Resolve(typeof(HistoricalPerformanceService)) as HistoricalPerformanceService;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var any = false;
            var unread = false;
            foreach (var s in inputs.Servers.Where(s => s.Enabled))
            {
                var token = Token(salt, s.Name);
                if (!seen.Add(token)) continue;
                var view = OwnImpactView.Read(store, s.Name, inputs.GeneratedUtc);
                any |= view.Newest is not null;
                unread |= view.CouldNotRead;
                servers.Add(OwnImpactServer(token, view));
            }
            // FR-5: a store read that failed is "could not read", never "not measured by this host" (C1-10).
            settings["status"] = any ? OwnImpactMath.Measured : unread ? CouldNotReadStatus : NotMeasuredByThisHost;
            return settings;
        }

        private static JsonObject OwnImpactServer(string token, OwnImpactServerView view)
        {
            var row = new JsonObject { ["token"] = token };
            if (view.CouldNotRead)
            {
                row["lastHour"] = new JsonObject { ["status"] = CouldNotReadStatus };   // C1-10: never 0%, never "none"
                return row;
            }
            if (view.Newest is not { } n)
            {
                row["lastHour"] = new JsonObject { ["status"] = "no row in the last 24 hours" };
                return row;
            }
            row["measuredBy"] = n.MeasuredBy;
            row["state"] = n.StateAfter;
            var hourUtc = n.HourUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            if (OwnImpactMath.IsMeasured(n.Status))
            {
                var share = OwnImpactMath.SharePercent(n);
                var machine = OwnImpactMath.MachinePercent(n.ComputerCpuMs, n.ServerCpuCount, n.CoveredSeconds);
                row["lastHour"] = new JsonObject
                {
                    ["hourUtc"] = hourUtc,
                    ["sharePercent"] = share is { } sh ? Math.Round(sh, 3) : (double?)null,
                    ["machinePercent"] = machine is { } m ? Math.Round(m, 4) : (double?)null,
                    ["serverCpuCount"] = n.ServerCpuCount,
                    ["computerCpuMs"] = n.ComputerCpuMs,
                    ["processCpuMs"] = n.ProcessCpuMs,
                    ["allCpuMs"] = n.AllCpuMs,
                    ["methodCpuMs"] = n.MethodCpuMs,
                    ["serverProcessCpuMs"] = n.ServerProcessCpuMs,
                    ["serverSchedCpuMs"] = n.ServerSchedCpuMs,
                    ["coveredSeconds"] = n.CoveredSeconds,
                    ["partial"] = n.Partial,
                };
            }
            else
            {
                row["lastHour"] = new JsonObject { ["hourUtc"] = hourUtc, ["status"] = n.Status };
            }
            row["lastDay"] = new JsonObject
            {
                ["hours"] = view.DayHours,
                ["sharePercent"] = view.DaySharePercent is { } d ? Math.Round(d, 3) : (double?)null,
            };
            var top3 = new JsonArray();
            if (OwnImpactMath.IsMeasured(n.Status) && n.Top3Json is { } json)
            {
                List<OwnImpactTopStatement> entries;
                try { entries = OwnImpactMath.ParseTop3(json); }
                catch (JsonException) { entries = new List<OwnImpactTopStatement>(); }
                foreach (var t in entries.Take(3))
                    top3.Add(new JsonObject { ["hash"] = t.Hash, ["cpuMs"] = t.CpuMs, ["execs"] = t.Execs });
            }
            row["top3"] = top3;
            return row;
        }

        /// <summary>R4/R7 (CC11): "srv-" and the first 8 hex digits of SHA-256(salt, the name in lower case). One helper for
        /// every build profile (the Portal tokenizer is compiled out of community).</summary>
        internal static string Token(byte[] salt, string serverName)
        {
            var name = Encoding.UTF8.GetBytes(serverName.Trim().ToLowerInvariant());
            var buffer = new byte[salt.Length + name.Length];
            Buffer.BlockCopy(salt, 0, buffer, 0, salt.Length);
            Buffer.BlockCopy(name, 0, buffer, salt.Length, name.Length);
            return "srv-" + Convert.ToHexString(SHA256.HashData(buffer)).Substring(0, 8).ToLowerInvariant();
        }

        /// <summary>The report as the file holds it: indented, UTF-8 without a BOM.</summary>
        public static string ToJson(JsonObject report) =>
            report.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
