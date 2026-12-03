/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Loads, saves, and queries dashboard configuration from a JSON file.
    /// When the file is missing or damaged it falls back to the 27-dashboard layout EMBEDDED IN THIS
    /// BUILD and writes nothing; <see cref="DefaultConfigGenerator"/>'s three-dashboard stub is the last
    /// resort and reaching it means the embedded resource is absent, which is a BUILD defect.
    /// Uses an O(1) dictionary cache for query lookups instead of scanning all panels.
    /// Monitors JSON files in the app directory for changes and reloads automatically.
    /// </summary>
    public class DashboardConfigService
    {
        private readonly ILogger<DashboardConfigService> _logger;
        private readonly string _configPath;
        private readonly string _backupPath;
        private DashboardConfigRoot _config;
        private FileSystemWatcher? _watcher;

        /// <summary>
        /// O(1) lookup cache mapping queryId -> QueryPair.
        /// Rebuilt on Load() and Save().
        /// </summary>
        private Dictionary<string, QueryPair> _queryCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// O(1) lookup cache mapping queryId -> PanelType string.
        /// Avoids O(dashboards × panels) scan on every delta-fetch call.
        /// </summary>
        private Dictionary<string, string> _panelTypeCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The TimeSeries panels that opted into retained history (<c>retainHistory: true</c>).
        /// Rebuilt with the other caches. Read on every TimeSeries fetch and on every collector tick,
        /// so it is a set lookup rather than a scan.
        /// </summary>
        private HashSet<string> _retainHistoryCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Optimization: Cache for parsed JSON to avoid repeated deserialization
        /// </summary>
        private string? _cachedJsonContent;
        private DateTime _lastJsonCheck = DateTime.MinValue;

        /// <summary>The options <c>Load()</c> reads this file with and <c>Save()</c> writes it
        /// with. Internal because <see cref="DashboardConfigMigrator.MatchKey"/> reads each panel through
        /// a strict copy of these same options, so "is this panel still a shipped body" is answered the
        /// way the app reads the panel. DashboardConfigMigratorSavedShapeTests goes red if these options
        /// stop writing every property (DefaultIgnoreCondition). A drift between these options and the
        /// migrator's strict copy only narrows matches (fail closed), and no test guards it.</summary>
        internal static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultBufferSize = 32768, // 32KB buffer for better performance
            PropertyNameCaseInsensitive = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
            UnknownTypeHandling = System.Text.Json.Serialization.JsonUnknownTypeHandling.JsonNode,
            PreferredObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate
        };

        /// <summary>Renders a whole config exactly as <c>Save()</c> writes it. The migrator's match
        /// key reads panels through these same options; DashboardConfigMigratorSavedShapeTests builds
        /// its app-saved fixtures with this function, and its saved-shape precondition goes red if these
        /// options stop writing every property.</summary>
        internal static string SerializeConfig(DashboardConfigRoot config) =>
            JsonSerializer.Serialize(config, SerializerOptions);

        // Optimization: Use streams for large JSON parsing.
        // A parse failure is deliberately NOT caught here: it must propagate to Load()'s handler,
        // which backs the corrupt file up to dashboard-config.json.corrupt.<timestamp>.json and logs
        // at Error. A local catch that swallowed it (returning defaults with only a Warning) hid the
        // corruption — no backup, no Error line — and silently collapsed the product from its full
        // dashboard set to DefaultConfigGenerator's three (honesty-hunt dashboards-r1-11).
        //
        // `DefaultConfigGenerator.Generate()`, AND THAT WAS A SECOND WAY TO SERVE THE STUB SILENTLY.
        // Neither is a reachable "the file is fine" answer, and both reported one. A file holding the
        // JSON literal `null` is valid JSON, so no exception fires, so Load()'s handler never ran: the
        // `??` handed back the 3-dashboard stub, Load() took its SUCCESS branch, set
        // Origin = ConfigOrigin.OperatorFile — a FALSE origin, the operator's file being served is not
        // the operator's file — logged at Debug, and every later save wrote the stub over the real
        // layout. The absent-path `??` was the same shape in a race: Load() tests File.Exists and this
        // method tests it again, so a delete between the two produced a stub reported as OperatorFile.
        //
        // Both now THROW instead, which routes into the handler this method's own comment insists on:
        // the unreadable file is copied to .corrupt.<timestamp>.json, an Error is logged, the fallback
        // is the EMBEDDED SHIPPED 27-dashboard layout, Origin says ShippedDefaultsAfterUnreadableFile,
        // and nothing is written. Pinned by DashboardConfigAbsentFileTests.
        // A_config_holding_the_json_literal_null_is_left_alone_and_never_reported_as_the_operators.
        //
        private DashboardConfigRoot LoadConfigFromDisk()
        {
            var configPath = _configPath;
            if (!File.Exists(configPath))
                configPath = _backupPath;

            if (!File.Exists(configPath))
                throw new FileNotFoundException(
                    "Neither the dashboard config nor its backup is present at read time. The caller "
                    + "tested for the file before calling, so reaching here means it was removed in "
                    + "between. That is an absence, never a config.", configPath);

            using var stream = File.OpenRead(configPath);
            return JsonSerializer.Deserialize<DashboardConfigRoot>(stream, SerializerOptions)
                   ?? throw new JsonException(
                       $"{configPath} is valid JSON but deserialised to null (the file holds the literal "
                       + "`null`). There is no configuration in it, so it is damage and is reported as "
                       + "damage rather than answered with built-in defaults.");
        }

        /// <summary>
        /// Event raised after the configuration has been saved and should be re-rendered.
        /// </summary>
        public event Action? OnConfigChanged;

        /// <summary>
        /// The currently loaded dashboard configuration.
        /// </summary>
        public DashboardConfigRoot Config => _config;

        /// <summary>
        /// Updates the in-memory configuration, saves to disk, and notifies subscribers of the change.
        /// Throws <see cref="SqlSafetyException"/> if the new configuration contains any blocked SQL patterns.
        /// </summary>
        public void UpdateConfig(DashboardConfigRoot newConfig)
        {
            var violations = CollectSafetyViolations(newConfig);
            if (violations.Count > 0)
            {
                throw new SqlSafetyException(
                    $"Dashboard configuration rejected: {violations.Count} unsafe query(s) detected. First: {violations[0]}",
                    "dashboard-config",
                    violations[0]);
            }
            _config = newConfig;
            RebuildQueryCache(_config);
            Save();
            NotifyChanged();
        }

        /// <summary>
        /// Scans all panel and support queries in the configuration for blocked SQL patterns.
        /// Returns a list of violation descriptions; empty if the configuration is safe.
        /// </summary>
        private static List<string> CollectSafetyViolations(DashboardConfigRoot config)
        {
            var violations = new List<string>();
            foreach (var dashboard in config.Dashboards ?? new List<DashboardDefinition>())
            {
                foreach (var panel in dashboard.Panels ?? new List<PanelDefinition>())
                {
                    if (string.IsNullOrEmpty(panel.Id) || panel.Query == null) continue;
                    var result = SqlSafetyValidator.Validate(panel.Query.SqlServer);
                    if (!result.IsSafe)
                        violations.Add($"Panel '{panel.Id}': {result.Reason}");
                }
            }
            foreach (var kvp in config.SupportQueries ?? new Dictionary<string, QueryPair>())
            {
                if (kvp.Value == null) continue;
                var result = SqlSafetyValidator.Validate(kvp.Value.SqlServer);
                if (!result.IsSafe)
                    violations.Add($"Support query '{kvp.Key}': {result.Reason}");
            }
            return violations;
        }

        public DashboardConfigService(ILogger<DashboardConfigService> logger)
            : this(logger,
                   Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "dashboard-config.json"),
                   Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "dashboard-config.backup.json"),
                   watchForChanges: true)
        {
        }

        /// <summary>
        /// The DISK constructor with its paths supplied — the production one delegates to it. Added
        /// 2026-09-11 (lane seeder-stub-freeze) because the absent-file path had <b>no test seam at all</b>:
        /// the only way to reach <see cref="Load"/> was through a constructor that hard-coded
        /// <c>AppDomain.CurrentDomain.BaseDirectory</c>, so the behaviour this lane changes could only ever
        /// be asserted by reading the source. It runs the same two steps in the same order as production
        /// (migrator, then load) so what the tests exercise is the production path, not a copy of it.
        /// <paramref name="watchForChanges"/> is the one difference: a test must not leave a
        /// FileSystemWatcher running on a temp folder it is about to delete.
        /// </summary>
        internal DashboardConfigService(ILogger<DashboardConfigService> logger,
                                        string configPath,
                                        string backupPath,
                                        bool watchForChanges)
        {
            _logger = logger;
            _configPath = configPath;
            _backupPath = backupPath;
            // Deliver any panel this product shipped broken and has since corrected to an install that
            // still carries the stock body, BEFORE Load reads the file. Only rewrites panels an operator
            // never edited; announces and returns on anything unreadable (never throws — this is a
            // constructor). Same shape as AlertDefinitionMigrator / ScriptConfigurationMigrator.
            DashboardConfigMigrator.RepairSupersededPanels(_configPath, _logger);
            _config = Load();
            if (watchForChanges) SetupFileWatcher();
        }

        /// <summary>
        /// Test seam (house pattern): builds the query caches directly from an in-memory config,
        /// with no disk I/O and no file watcher. Exercises the load-path cache rebuild in isolation
        /// (the fail-closed skip of blocked queries). Mirrors ScheduledTaskDefinitionService's path
        /// seam.
        /// </summary>
        internal DashboardConfigService(ILogger<DashboardConfigService> logger, DashboardConfigRoot config)
        {
            _logger = logger;
            _configPath = string.Empty;
            _backupPath = string.Empty;
            _config = config;
            RebuildQueryCache(_config);
        }

        /// <summary>
        /// Sets up a FileSystemWatcher to monitor JSON files in the app directory for changes.
        /// When a JSON file changes, reloads the dashboard configuration.
        /// </summary>
        private void SetupFileWatcher()
        {
            try
            {
                // Derived from _configPath rather than recomputed from BaseDirectory (2026-09-11): the two
                // were the same string in production and only the same BY COINCIDENCE, so a seam that moved
                // the config path would have left the watcher pointed at the old folder.
                var configDir = Path.GetDirectoryName(_configPath);
                if (string.IsNullOrEmpty(configDir) || !Directory.Exists(configDir))
                {
                    _logger.LogWarning("Config directory not found: {ConfigDir}", configDir);
                    return;
                }

                _watcher = new FileSystemWatcher(configDir)
                {
                    Filter = "*.json",
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                    IncludeSubdirectories = false
                };

                _watcher.Changed += OnJsonFileChanged;
                _logger.LogDebug("File watcher started for *.json in {ConfigDir}", configDir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to setup config file watcher");
            }
        }

        /// <summary>
        /// Handles JSON file change events. Only reloads dashboard-config.json.
        /// </summary>
        private void OnJsonFileChanged(object sender, FileSystemEventArgs e)
        {
            // Compared against the bound path's own file name rather than a retyped literal, for the same
            // reason the watched folder is (2026-09-11): the literal and _configPath agreed only by
            // coincidence, and a seam that moved the path would have watched for the wrong name.
            if (e.Name?.Equals(Path.GetFileName(_configPath), StringComparison.OrdinalIgnoreCase) == true)
            {
                _logger.LogInformation("Detected change in {FileName}, reloading configuration", e.Name);

                // Small delay to ensure file is fully written
                Task.Delay(100).ContinueWith(_ =>
                {
                    try
                    {
                        var newConfig = Load();
                        _logger.LogInformation("Reloaded config with {Count} dashboards", newConfig.Dashboards.Count);
                        NotifyChanged();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error reloading dashboard config");
                    }
                });
            }
        }

        /// <summary>Where the configuration this service is serving actually came from. Exposed because
        /// "somebody must be told" has to be inspectable, not only log-shaped.</summary>
        public enum ConfigOrigin
        {
            /// <summary>Read from the file on disk. The normal case, and the only one that is the
            /// operator's.</summary>
            OperatorFile,

            /// <summary>The file was not there. Running on the shipped dashboard config embedded in this
            /// assembly — the right layout, but not the operator's file.</summary>
            ShippedDefaultsFromAssembly,

            /// <summary>The file was there and did not parse. Running on the embedded shipped config; the
            /// unreadable file has been copied aside and is untouched.</summary>
            ShippedDefaultsAfterUnreadableFile,

            /// <summary><b>The worst case.</b> Neither the file nor the embedded shipped config could be
            /// read, so this is <see cref="DefaultConfigGenerator"/>'s stub — three dashboards where the
            /// product ships 27. An absent or empty embedded resource is a BUILD defect, never a skip.</summary>
            BuiltInGeneratorStub
        }

        /// <summary>How <see cref="Load"/> resolved the configuration currently in memory.</summary>
        public ConfigOrigin Origin { get; private set; } = ConfigOrigin.OperatorFile;

        /// <summary>
        /// Loads configuration from disk. When the file is absent or does not parse, falls back — and
        /// <b>WRITES NOTHING</b>.
        ///
        /// <para><b>WHAT CHANGED ON 2026-09-11 AND WHY (lane seeder-stub-freeze, ruled by Adrian).</b>
        /// This method used to end with <c>if (!File.Exists(_configPath)) { Save(); }</c>, which PERSISTED
        /// <see cref="DefaultConfigGenerator"/>'s stub — three dashboards where the product ships 27, a
        /// measured 100,274 bytes against the shipped 481,763 — into <c>config\dashboard-config.json</c>.
        /// Two things then made it permanent. <see cref="ConfigDefaultsSeeder"/> is create-if-absent, so
        /// every later seeding pass found the stub present and recorded <c>dashboard-config.json:Kept</c>;
        /// and <see cref="Save"/> copies the previous file to <c>dashboard-config.backup.json</c> ONLY if
        /// one exists, so on the absent path there was no backup by construction. A packaging slip became
        /// a permanent three-dashboard product with no trace of the 27 anywhere on the install.</para>
        ///
        /// <para><b>THE RULING: on absence, never persist; run on the best available default; warn loud.
        /// Do NOT refuse to start</b> — turning a packaging slip into a customer outage is the worse
        /// failure.</para>
        ///
        /// <para><b>"BEST AVAILABLE DEFAULT" IS THE EMBEDDED SHIPPED CONFIG, NOT THE GENERATOR.</b>
        /// <c>SQLTriage.csproj</c> embeds <c>Config\dashboard-config.json</c> as a resource, and
        /// <see cref="DashboardConfigMigrator.ReadShippedDefaults"/> already read it one line before this
        /// method wrote the wrong thing — the correct artefact was in the assembly the whole time. So the
        /// fallback is the real 27-dashboard layout; the generator stub is the last resort, and reaching it
        /// means the embedded resource is absent or unreadable, which is a BUILD defect and is said as
        /// one.</para>
        ///
        /// <para>The pins are <c>Tests\SQLTriage.Tests\DashboardConfigAbsentFileTests.cs</c>, which
        /// exercise this method through the internal disk constructor rather than reading the source.</para>
        /// </summary>
        private DashboardConfigRoot Load()
        {
            if (File.Exists(_configPath))
            {
                try
                {
                    var config = LoadConfigFromDisk();
                    if (config != null)
                    {
                        _logger.LogDebug("Deserialized config with {Count} dashboards", config.Dashboards?.Count ?? 0);

                        _config = config;
                        Origin = ConfigOrigin.OperatorFile;
                        if (PatchMissingDashboards(config))
                        {
                            Save();
                        }
                        RebuildQueryCache(config);
                        return config;
                    }
                }
                catch (Exception ex)
                {
                    // Enterprise Polish: Backup the corrupt file for analysis instead of just swallowing the error
                    var corruptPath = _configPath + $".corrupt.{DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}.json";
                    try { File.Copy(_configPath, corruptPath, true); } catch { /* Best effort */ }

                    _logger.LogError(ex, "Error deserializing config from '{ConfigPath}'. Corrupt file backed up to '{CorruptPath}'. Falling back to defaults",
                        _configPath, corruptPath);
                }
            }

            // ── THE FILE IS NOT THERE, OR IT WAS THERE AND DID NOT PARSE ──────────────────────────
            var fileIsAbsent = !File.Exists(_configPath);
            var shipped = TryReadShippedConfigFromAssembly(out var shippedDetail);

            if (shipped != null)
            {
                _config = shipped;
                Origin = fileIsAbsent
                    ? ConfigOrigin.ShippedDefaultsFromAssembly
                    : ConfigOrigin.ShippedDefaultsAfterUnreadableFile;
                RebuildQueryCache(shipped);

                _logger.LogError(
                    "[DashboardConfig] {Path} {State}. The dashboards are being served from the layout "
                    + "EMBEDDED IN THIS BUILD ({Dashboards} dashboard(s)). That is the shipped layout, but NOT your "
                    + "file. NOTHING HAS BEEN WRITTEN: no file has been created at that path and no backup "
                    + "has been taken, so whatever is or is not there is exactly as it was. If you had tuned "
                    + "your dashboards, that tuning is not being read. Restore the file, or re-extract the "
                    + "release to let first-run seeding create it from {DefaultsFolder}\\.",
                    _configPath,
                    fileIsAbsent ? "does not exist" : "exists and could not be read",
                    shipped.Dashboards?.Count ?? 0,
                    Services.ConfigDefaultsSeeder.DefaultsFolderName);

                return shipped;
            }

            // ── LAST RESORT. Reaching here means the embedded shipped config is absent or unreadable,
            // which is a defect in THIS BUILD rather than in the install — ABSENT OR EMPTY IS A FAILURE,
            // never a skip, so it is named as a build defect and not logged as a normal fallback.
            var defaultConfig = DefaultConfigGenerator.Generate();
            _config = defaultConfig;
            Origin = ConfigOrigin.BuiltInGeneratorStub;
            RebuildQueryCache(defaultConfig);

            _logger.LogError(
                "[DashboardConfig] {Path} {State} AND the dashboard layout embedded in this build could not "
                + "be read ({Detail}). That second half is a BUILD DEFECT, not an install problem. Falling "
                + "back to the built-in generator, which produces {Count} dashboard(s) where this product "
                + "ships 27, so most of the product's dashboards are simply not present in this process. "
                + "NOTHING HAS BEEN WRITTEN. Report this build.",
                _configPath,
                fileIsAbsent ? "does not exist" : "exists and could not be read",
                shippedDetail,
                defaultConfig.Dashboards.Count);

            // ⚠ THE Save() THAT USED TO BE HERE IS GONE ON PURPOSE, and it is the whole point of the lane.
            // Writing a built-in default to the operator's path is the silent replacement this method
            // existed to stop. Re-adding it, on any branch, re-opens it — DashboardConfigAbsentFileTests
            // goes red on exactly that mutation.
            return defaultConfig;
        }

        /// <summary>
        /// The shipped dashboard layout embedded in this assembly, or null with a reason. The resource is
        /// the same <c>Config\dashboard-config.json</c> the payload ships, so this is the real
        /// 27-dashboard layout rather than a reconstruction of it.
        ///
        /// <para><b>Null is returned for absent, empty, unparseable AND for a parse that yields no
        /// dashboards.</b> A config with zero dashboards would render an empty product while reporting
        /// success, which is the fail-toward-clean direction this codebase has been bitten by.</para>
        /// </summary>
        internal static DashboardConfigRoot? TryReadShippedConfigFromAssembly(out string detail)
        {
            string? text;
            try
            {
                text = DashboardConfigMigrator.ReadShippedDefaults();
            }
            catch (Exception ex)
            {
                detail = "the embedded resource threw " + ex.GetType().Name;
                return null;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                detail = "no embedded " + DashboardConfigMigrator.ShippedResourceSuffix + " resource, or it is empty";
                return null;
            }

            try
            {
                var config = JsonSerializer.Deserialize<DashboardConfigRoot>(text, SerializerOptions);
                if (config?.Dashboards is null || config.Dashboards.Count == 0)
                {
                    detail = "the embedded resource parsed but declares no dashboards";
                    return null;
                }
                detail = "read " + config.Dashboards.Count + " dashboard(s) from the embedded resource";
                return config;
            }
            catch (Exception ex)
            {
                detail = "the embedded resource did not parse: " + ex.GetType().Name;
                return null;
            }
        }

        /// <summary>
        /// Ensures that dashboards defined in the default configuration exist in the loaded configuration.
        /// Returns true if any dashboards were added.
        /// </summary>
        private bool PatchMissingDashboards(DashboardConfigRoot loadedConfig)
        {
            var defaultConfig = DefaultConfigGenerator.Generate();
            bool modified = false;

            if (loadedConfig.Dashboards == null) loadedConfig.Dashboards = new List<DashboardDefinition>();
            if (loadedConfig.SupportQueries == null) loadedConfig.SupportQueries = new Dictionary<string, QueryPair>();

            foreach (var defaultDashboard in defaultConfig.Dashboards)
            {
                if (!loadedConfig.Dashboards.Any(d => string.Equals(d.Id, defaultDashboard.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    loadedConfig.Dashboards.Add(defaultDashboard);
                    modified = true;
                }
            }
            return modified;
        }

        /// <summary>
        /// Judges a query for the cache rebuild: warns when the SQL carries a dangerous OS/system-exec
        /// pattern, and returns whether it is safe to place in the executable cache. A null/empty query
        /// has nothing to run and is treated as cacheable.
        ///
        /// <para>This is the load-path counterpart to <see cref="UpdateConfig"/>'s throw. The save
        /// path rejects an unsafe config outright; the load path cannot throw (a hand-edited or
        /// tampered config file would take the whole dashboard down), so instead it FAILS CLOSED —
        /// the blocked query is left out of the cache and the executor can never pull it — while
        /// still logging the violation. Before the exec-surface-safety lane, the load path warned but
        /// cached and ran the blocked query anyway (security-5).</para>
        ///
        /// <para><b>Why the per-statement guard here, not the wall (fix round 1, 2026-08-31).</b> The
        /// load path gates with <see cref="DangerousExecGuard.Inspect"/> (a per-statement OS/system-exec
        /// gate), NOT the <see cref="SqlSafetyValidator"/> read-only wall the save path uses. The wall
        /// waives a whole BATCH that contains any <c>SELECT … FROM sys.*</c> read, so a tampered panel
        /// <c>SELECT 1 FROM sys.databases; EXEC xp_cmdshell …</c> would be waived, cached, and run raw
        /// (the batch-waiver bypass this lane closed on the operator surfaces stayed open on the
        /// dashboard). The wall also FALSE-POSITIVED on a shipped read-only panel whose result string
        /// merely displays a <c>CREATE INDEX</c> recommendation, dropping it from the cache. The
        /// per-statement guard closes the bypass (each statement is judged alone) and clears the
        /// false-positive (it blanks string literals and does not block maintenance DDL such as
        /// CREATE INDEX). The save path keeps the stricter wall as defense in depth — its stricter
        /// save-time posture is deliberate; only the LOAD path was mis-gated.</para>
        /// </summary>
        private static bool WarnIfUnsafe(string queryId, string? sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return true;
            var verdict = DangerousExecGuard.Inspect(sql);
            if (!verdict.IsAllowed)
            {
                Serilog.Log.Warning("SECURITY: query '{QueryId}' blocked: {Reason}", queryId, verdict.Reason);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Builds the O(1) query lookup cache from panel definitions and support queries.
        /// Called once on load and after each save/reset.
        ///
        /// <para>INVARIANT: panel ids are unique across the whole config, except the ruled exceptions in
        /// DashboardPanelIds.RuledSharedIds, because every cache here and every result cache in
        /// CachingQueryExecutor is keyed by panel id alone. The query, type and retention caches below keep the LAST copy of a repeated id; <see cref="FindPanelAndDashboard"/>
        /// keeps the FIRST. Guarded for the shipped file and the generated fallback by
        /// DashboardPanelIdUniquenessTests. An installed config that still repeats an id is named in the
        /// log, once per id, with the restore that fixes it (<see cref="WarnAboutRepeatedPanelIds"/>).</para>
        /// </summary>
        private void RebuildQueryCache(DashboardConfigRoot config)
        {
            WarnAboutRepeatedPanelIds(config);

            var cache = new Dictionary<string, QueryPair>(StringComparer.OrdinalIgnoreCase);
            var typeCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var retainCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void IndexPanel(PanelDefinition panel)
            {
                if (string.IsNullOrEmpty(panel.Id)) return;
                // Fail closed: if the panel's query trips the per-statement dangerous-exec guard it is
                // left out of the executable cache entirely (query, type, and retention), so no executor
                // can pull it. The violation is still logged. See WarnIfUnsafe for why the load path
                // uses the guard rather than the wall, and skips rather than throws.
                if (!WarnIfUnsafe(panel.Id, panel.Query?.SqlServer))
                    return;
                cache[panel.Id] = panel.Query!;
                typeCache[panel.Id] = panel.PanelType!;
                // Retention is only meaningful for a series of measurements over time. A retainHistory
                // flag on any other panel type is ignored rather than honoured, so a stray flag in an
                // edited config cannot start writing rows nothing can read.
                if (panel.RetainHistory && string.Equals(panel.PanelType, "TimeSeries", StringComparison.OrdinalIgnoreCase))
                    retainCache.Add(panel.Id);
            }

            // Index all panels across all dashboards — includes tab panels for merged dashboards.
            foreach (var dashboard in config.Dashboards)
            {
                foreach (var panel in dashboard.Panels)
                    IndexPanel(panel);
                if (dashboard.Tabs != null)
                    foreach (var tab in dashboard.Tabs)
                        foreach (var panel in tab.Panels)
                            IndexPanel(panel);
            }

            // Index all support queries (support queries override panels if there's a collision).
            // Fail closed here too: a blocked support query is skipped, not cached (security-5).
            foreach (var kvp in config.SupportQueries)
            {
                if (!WarnIfUnsafe(kvp.Key, kvp.Value?.SqlServer))
                    continue;
                cache[kvp.Key] = kvp.Value!;
            }

            _queryCache = cache;
            _panelTypeCache = typeCache;
            _retainHistoryCache = retainCache;
        }

        /// <summary>
        /// Logs one warning per panel id that <paramref name="config"/> uses more than once
        /// (<see cref="DashboardPanelIds.FindRepeatedIds"/>). The shipped file repeats none beyond
        /// DashboardPanelIds.RuledSharedIds, which that walk leaves out, so none is logged for it; an install
        /// whose panels the startup migrator could not reach (edited, or added by hand) can. The text
        /// names every copy, whose query they all run, whose database they all use, and the dashboard
        /// to restore in Settings. Text asserted by
        /// DashboardPanelIdUniquenessTests.The_load_warns_once_per_repeated_id_and_names_the_restore.
        /// </summary>
        private void WarnAboutRepeatedPanelIds(DashboardConfigRoot config)
        {
            var repeated = DashboardPanelIds.FindRepeatedIds(config);
            if (repeated.Count == 0) return;

            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dashboard in config.Dashboards)
                if (dashboard is not null && !string.IsNullOrEmpty(dashboard.Id) && !titles.ContainsKey(dashboard.Id))
                    titles[dashboard.Id] = dashboard.Title;

            string Name(string dashboardId) =>
                titles.TryGetValue(dashboardId, out var title) && !string.IsNullOrWhiteSpace(title) ? $"\"{title}\"" : dashboardId;
            string Site(DashboardPanelIds.PanelSite s) =>
                titles.TryGetValue(s.DashboardId, out var title) && !string.IsNullOrWhiteSpace(title)
                    ? $"\"{title}\" ({s.DashboardId}{(s.TabId is null ? "" : ", tab " + s.TabId)}, panel {s.Index + 1})"
                    : $"{s.DashboardId}{(s.TabId is null ? "" : ", tab " + s.TabId)} (panel {s.Index + 1})";

            foreach (var r in repeated)
            {
                var sites = string.Join(", ", r.Sites.Select(Site));
                // The copies other than the last one run another panel's query: restoring their
                // dashboards gives them back their own. For repeats within one dashboard that is the
                // dashboard itself.
                var restore = string.Join(", ", r.Sites.Take(r.Sites.Count - 1)
                    .Select(s => s.DashboardId).Distinct(StringComparer.OrdinalIgnoreCase).Select(Name));

                if (r.BodiesIdentical)
                    _logger.LogWarning(
                        "Panel id '{PanelId}' is used by {Count} panels with the same definition: {Sites}. Each still shows its own data. To remove the repeat, use Restore a Dashboard in Settings on {Restore}. That puts the dashboard back to the shipped version and drops your edits to it",
                        r.Id, r.Sites.Count, sites, restore);
                else
                    _logger.LogWarning(
                        "Panel id '{PanelId}' is used by {Count} panels: {Sites}. Panels find their query by id alone, so every copy runs the query of the copy on {QueryDashboard}, uses the database of the copy on {DatabaseDashboard}, and shares its cached results. {Restore} is showing another panel's data. To give it back its own panels, restore it with Restore a Dashboard in Settings. That puts the dashboard back to the shipped version and drops your edits to it",
                        r.Id, r.Sites.Count, sites, Name(r.Sites[^1].DashboardId), Name(r.Sites[0].DashboardId), restore);
            }
        }

        /// <summary>
        /// Persists the current configuration to disk. Creates a backup of the previous file first.
        /// </summary>
        public void Save()
        {
            if (File.Exists(_configPath))
            {
                // K12 (TransientHandleReplaceMoveCensusTests): an overwriting copy is a replace of the backup; a scanner
                // or an editor holding it for a moment is retried by the shared mover (bounded: 1,575 ms in all).
                AtomicFileMover.CopyOverTarget(_configPath, _backupPath);
            }

            var json = SerializeConfig(_config);
            File.WriteAllText(_configPath, json);

            // Rebuild cache after save in case config was mutated
            RebuildQueryCache(_config);
        }

        /// <summary>
        /// Fires the <see cref="OnConfigChanged"/> event so subscribers (dashboards) can re-render.
        /// </summary>
        public void NotifyChanged()
        {
            OnConfigChanged?.Invoke();
        }

        /// <summary>
        /// Saves the current configuration and notifies subscribers of the change.
        /// </summary>
        public void SaveAndNotify()
        {
            Save();
            NotifyChanged();
        }

        /// <summary>
        /// Returns (true, null) if json deserialises into a DashboardConfigRoot, otherwise
        /// (false, errorMessage). Its one caller was the Dashboard Editor page, deleted on
        /// 2026-06-13; nothing calls it now (recorded by lane sweep2-wp2c, kept, not deleted).
        /// </summary>
        public (bool valid, string? error) ValidateJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return (false, "JSON is empty.");
            try
            {
                var config = JsonSerializer.Deserialize<DashboardConfigRoot>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (config == null)
                    return (false, "JSON parsed to null.");
                return (true, null);
            }
            catch (JsonException ex)
            {
                return (false, $"Line {ex.LineNumber + 1}, position {ex.BytePositionInLine}: {(global::SQLTriage.Data.Services.SafeErrorText.ForSharedStore(ex, _logger))}");
            }
        }

        /// <summary>
        /// The dashboards an operator can restore to the state this build ships, in catalogue order.
        /// Empty when the shipped catalogue is not embedded in this build, so the Settings picker offers
        /// nothing rather than offering a control that would refuse every id.
        /// </summary>
        public IReadOnlyList<(string Id, string Title)> GetRestorableDashboards() =>
            DashboardFactoryReset.ListShipped().Select(d => (d.Id, d.Title)).ToList();

        /// <summary>What a restore did, in the terms the Settings page reports to the operator.</summary>
        /// <param name="Success">The operator got what they asked for. False means nothing was written
        /// AND the dashboard is not at its shipped state.</param>
        /// <param name="Changed">The file on disk changed. False with <paramref name="Success"/> true is
        /// the already-at-shipped-state case.</param>
        public sealed record DashboardResetReport(bool Success, bool Changed, string Message);

        /// <summary>
        /// Restores ONE dashboard to the state this build ships and reloads the configuration.
        ///
        /// <para>This is the real factory reset: it replaces that dashboard's panels, queries, titles,
        /// thresholds, layout, tabs and every <c>enabled</c> flag with the shipped ones, and reads or
        /// writes no other dashboard. The previous file is copied to dashboard-config.backup.json first,
        /// and only when there is something to write. It replaced <c>ResetToDefault()</c>, which called
        /// <c>DefaultConfigGenerator.Generate()</c> — three dashboards where the product ships 27 — and
        /// saved that over the operator's file. That method had no production caller, which is the only
        /// reason it never cost anyone 24 dashboards; it is gone rather than left for the next caller.
        /// decisions 2026-08-26 18:23, ruling 2.</para>
        /// </summary>
        public DashboardResetReport ResetDashboardToShipped(string dashboardId)
        {
            if (string.IsNullOrWhiteSpace(dashboardId))
                return new DashboardResetReport(false, false, "Choose a dashboard to restore first.");

            var result = DashboardFactoryReset.ResetDashboard(_configPath, _backupPath, dashboardId, _logger);

            if (result.Changed)
            {
                // Read back what was written rather than patching the in-memory model, so what the app
                // now serves is what is on disk. The file watcher would also fire; doing it here means
                // the operator's next render is correct whether or not it did.
                _config = Load();
                NotifyChanged();
            }

            var message = result.Outcome switch
            {
                DashboardFactoryReset.ResetOutcome.Restored =>
                    $"Restored \"{result.Title}\" to the shipped defaults: {result.PanelCount} panel(s). "
                    + "No other dashboard was changed. The previous file is in Config/dashboard-config.backup.json.",
                DashboardFactoryReset.ResetOutcome.Added =>
                    $"\"{result.Title}\" was not in your configuration and has been added back at the shipped "
                    + $"defaults: {result.PanelCount} panel(s). No other dashboard was changed.",
                DashboardFactoryReset.ResetOutcome.AlreadyShipped =>
                    $"\"{result.Title}\" already matches the shipped defaults. Nothing was written.",
                DashboardFactoryReset.ResetOutcome.NotInCatalogue =>
                    $"This version ships no dashboard called \"{dashboardId}\", so there is no shipped state "
                    + "to restore. Nothing was written.",
                _ =>
                    "Could not read Config/dashboard-config.json, so nothing was restored. The file has not "
                    + "been replaced or rewritten. Check the log for the reason."
            };

            var success = result.Outcome is DashboardFactoryReset.ResetOutcome.Restored
                or DashboardFactoryReset.ResetOutcome.Added
                or DashboardFactoryReset.ResetOutcome.AlreadyShipped;

            return new DashboardResetReport(success, result.Changed, message);
        }

        /// <summary>
        /// Resolves the SQL query text for a given query identifier and data source type.
        /// Uses O(1) dictionary lookup instead of scanning all panels.
        /// </summary>
        /// <param name="queryId">The query/panel identifier (e.g., "repo.perf_counters").</param>
        /// <param name="dataSourceType">"SqlServer" or "liveQueries".</param>
        /// <returns>The SQL query string for the specified data source.</returns>
        /// <exception cref="KeyNotFoundException">Thrown when the query ID is not found.</exception>
        public string GetQuery(string queryId, string dataSourceType, int sqlMajorVersion = 0)
        {
            if (_queryCache.TryGetValue(queryId, out var queryPair))
            {
                // Use legacy query for SQL Server 2017 and earlier (major version < 15)
                if (sqlMajorVersion > 0 && sqlMajorVersion < 15 && !string.IsNullOrEmpty(queryPair.SqlServerLegacy))
                    return queryPair.SqlServerLegacy;
                return queryPair.SqlServer;
            }

            throw new KeyNotFoundException($"Query '{queryId}' not found in dashboard configuration.");
        }

        /// <summary>
        /// Returns true if the query ID exists in the cache.
        /// </summary>
        /// <param name="queryId">The query/panel identifier to look up.</param>
        public bool HasQuery(string queryId)
        {
            return _queryCache.ContainsKey(queryId);
        }

        /// <summary>
        /// Finds a panel by query ID, searching both a dashboard's flat <c>Panels</c> list and,
        /// for tabbed dashboards (e.g. memory's Overview/Analysis split), every tab's panels.
        /// Returns the panel together with the dashboard that owns it (needed for default-database
        /// inheritance). Not cached — called only from the two lookups below, which are per-query,
        /// per-load operations, not hot-path per-row work.
        /// </summary>
        private (PanelDefinition panel, DashboardDefinition dashboard)? FindPanelAndDashboard(string queryId)
        {
            foreach (var dashboard in _config.Dashboards)
            {
                var panel = dashboard.Panels.FirstOrDefault(p => string.Equals(p.Id, queryId, StringComparison.OrdinalIgnoreCase));
                if (panel != null)
                    return (panel, dashboard);

                if (dashboard.Tabs != null)
                {
                    foreach (var tab in dashboard.Tabs)
                    {
                        var tabPanel = tab.Panels.FirstOrDefault(p => string.Equals(p.Id, queryId, StringComparison.OrdinalIgnoreCase));
                        if (tabPanel != null)
                            return (tabPanel, dashboard);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Gets the effective default database for a panel, inheriting from dashboard if not specified.
        /// </summary>
        public string GetEffectiveDefaultDatabase(string queryId)
        {
            var found = FindPanelAndDashboard(queryId);
            return found.HasValue
                ? found.Value.panel.GetEffectiveDefaultDatabase(found.Value.dashboard.DefaultDatabase)
                : "master"; // fallback
        }

        /// <summary>
        /// Gets a panel's own <c>requiresDatabase</c> value (raw, not inherited) for a query ID.
        /// <c>null</c> means the panel is absent (falls back to "no opt-out") or its
        /// <c>requiresDatabase</c> field is unset (inherits the dashboard's gate — today's
        /// behaviour). <c>""</c> means the panel explicitly opted out of the dashboard's database
        /// requirement (see <see cref="PanelDefinition.RequiresDatabase"/>) — the discriminator
        /// <see cref="DashboardDatabaseResolver.Resolve"/> uses to decide whether the panel should
        /// ever be retargeted by <see cref="ServerConnectionManager.CurrentServer"/>'s Database
        /// override (e.g. the dashboard-forced catalog, or the Query Store database selector).
        /// </summary>
        public string? GetPanelRequiresDatabase(string queryId)
        {
            return FindPanelAndDashboard(queryId)?.panel.RequiresDatabase;
        }

        /// <summary>
        /// Gets the panel type for a given query ID using O(1) cache lookup.
        /// </summary>
        public string GetPanelType(string queryId)
        {
            return _panelTypeCache.TryGetValue(queryId, out var panelType) ? panelType : "Unknown";
        }

        /// <summary>
        /// True when this panel opted into retained history. O(1); a panel that is absent, disabled at
        /// the config level or not a TimeSeries returns false.
        /// </summary>
        public bool RetainsHistory(string queryId) => _retainHistoryCache.Contains(queryId);

        /// <summary>
        /// Every panel id that opted into retained history. This is the collector's work list, so it is
        /// also the exact set of panels that cost disk — the answer to "what is retention keeping?".
        /// </summary>
        public IReadOnlyCollection<string> GetHistoryRetainedPanelIds() => _retainHistoryCache.ToArray();
    }
}
