/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.Management.Assessment;
using Microsoft.SqlServer.Management.Common;
using SQLTriage.Data;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services;

// BM:SqlAssessmentService.Class — runs SQL Vulnerability Assessment using Microsoft Assessment API
/// <summary>
/// Service for running SQL Vulnerability Assessment using Microsoft SQL Assessment API.
/// The Microsoft SQL Assessment engine runs its embedded ruleset; the bundle's ruleset.json feeds display metadata.
/// When the engine fails and the bundle carries a ruleset, every ruleset rule is reported NOT RUN (nothing from the
/// ruleset is executed); with no ruleset (free tier) the built-in comprehensive checks run instead.
/// Invariant I1 (no row is Passed unless its probe completed and its rule was evaluated):
/// <see cref="SQLTriage.Data.Services.Assessment.AssessmentResultClassifier"/>; counts: <see cref="AssessmentSummary.FromResults"/>.
/// </summary>
public class SqlAssessmentService
{
    private readonly ILogger<SqlAssessmentService> _logger;
    private readonly ServerConnectionManager _connectionManager;
    private readonly AzureBlobExportService? _blobExport;
    private readonly IBundleAccessor _bundle;
    private readonly ISeatRegister? _seats;
    private readonly BuildCatalogueService? _buildCatalogue;

    /// <summary>Progress only: the rows the CURRENT run has produced, read by the VA page's "checks found so far"
    /// line while it polls (VulnerabilityAssessment.razor.cs). Reset when a run starts and set once when its rows are
    /// final. NOT a tally: every count a report shows is derived from rows by <see cref="AssessmentSummary.FromResults"/>
    /// (I2). The service is a singleton, so under parallel runs this shows whichever run wrote last; nothing reports it.
    /// The pass and fail tallies that sat beside it were deleted (lane bundle-assessment-probe-honesty).</summary>
    public int TotalChecksRun { get; private set; }

    // Lazy-loaded state — invalidated whenever the bundle state changes.
    private readonly object _lock = new();
    private List<AssessmentCheckDefinition>? _cachedCheckDefs;
    private Dictionary<string, AssessmentCheckDefinition>? _cachedCheckDefById;
    private bool _cachedFromRuleset;
    private bool _checkDefsLoaded;

    public SqlAssessmentService(
        ILogger<SqlAssessmentService> logger,
        ServerConnectionManager connectionManager,
        IBundleAccessor bundle,
        AzureBlobExportService? blobExport = null,
        ISeatRegister? seats = null,
        BuildCatalogueService? buildCatalogue = null)
    {
        _seats = seats;
        // DI supplies the singleton (ServiceCollectionExtensions); a direct construction without it (tests) gets the
        // "build reference could not be loaded" not-run row in place of the engine's LatestCU, never silence.
        _buildCatalogue = buildCatalogue;
        _logger = logger;
        _connectionManager = connectionManager;
        _blobExport = blobExport;
        _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));

        // Invalidate cached parse whenever a new bundle is loaded.
        _bundle.BundleStateChanged += (_, _) =>
        {
            lock (_lock) { _checkDefsLoaded = false; _cachedCheckDefs = null; _cachedCheckDefById = null; _cachedFromRuleset = false; }
        };
    }

    /// <summary>
    /// Returns the lazily-parsed check definitions from the bundle.
    /// Thread-safe; invalidated by BundleStateChanged.
    /// Falls back to built-in comprehensive checks when ruleset.json is absent from the bundle or fails to parse;
    /// FromRuleset says which (the engine-failure path reports ruleset rules NOT RUN and executes only built-ins).
    /// </summary>
    internal (List<AssessmentCheckDefinition> Checks, Dictionary<string, AssessmentCheckDefinition> ById, bool FromRuleset) GetCheckDefinitions()
    {
        lock (_lock)
        {
            if (_checkDefsLoaded)
                return (_cachedCheckDefs!, _cachedCheckDefById!, _cachedFromRuleset);

            _checkDefsLoaded = true;
            var text = _bundle.GetText("Config/ruleset.json");
            if (text is null)
            {
                _logger.LogWarning(
                    "ruleset.json not in current bundle (tier={Tier}); SqlAssessmentService using built-in fallback checks.",
                    _bundle.Tier);
                _cachedCheckDefs = GetComprehensiveChecks();
                _cachedCheckDefById = BuildById(_cachedCheckDefs);
                _cachedFromRuleset = false;
                return (_cachedCheckDefs, _cachedCheckDefById, _cachedFromRuleset);
            }

            var checks = new List<AssessmentCheckDefinition>();
            var fromRuleset = true;
            try
            {
                // Parse bundle text — same logic as the original file-based loader
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;

                // Build probe lookup: name -> first implementation with a query/sql string. A probe with no query/sql
                // string yields no executable check (the PowerShell/WMI/Registry executors are gone: no shipped probe
                // reached them, and they probed this box rather than the target).
                var probeMap = new Dictionary<string, ImplementationDefinition>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("probes", out var probesEl))
                {
                    foreach (var probeProp in probesEl.EnumerateObject())
                    {
                        foreach (var probeItem in probeProp.Value.EnumerateArray())
                        {
                            if (!probeItem.TryGetProperty("implementation", out var implEl)) continue;
                            var impl = new ImplementationDefinition
                            {
                                Query = implEl.TryGetProperty("query", out var q) ? GetStringOrJoinArray(q) : null,
                                Sql = implEl.TryGetProperty("sql", out var s) ? GetStringOrJoinArray(s) : null,
                            };
                            if (impl.Query != null || impl.Sql != null)
                            {
                                probeMap.TryAdd(probeProp.Name, impl);
                                break; // first executable implementation wins
                            }
                        }
                    }
                }

                if (!root.TryGetProperty("rules", out var rulesEl))
                {
                    _logger.LogWarning("No 'rules' array found in ruleset.json");
                }
                else
                {
                    int ruleCount = 0;
                    foreach (var ruleEl in rulesEl.EnumerateArray())
                    {
                        // Only process "definition" items (skip "override", "probe", etc.)
                        var itemType = ruleEl.TryGetProperty("itemType", out var itEl) ? itEl.GetString() ?? "" : "";
                        if (!itemType.Equals("definition", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(itemType))
                            continue;
                        ruleCount++;

                        // id can be a string or an array — take first string value
                        string checkId = "";
                        if (ruleEl.TryGetProperty("id", out var idEl))
                            checkId = idEl.ValueKind == System.Text.Json.JsonValueKind.Array
                                ? (idEl.EnumerateArray().FirstOrDefault().GetString() ?? "")
                                : idEl.GetString() ?? "";

                        var displayName = ruleEl.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
                        var description = ruleEl.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "";
                        var businessImpact = ruleEl.TryGetProperty("business_impact", out var bi) ? bi.GetString() ?? "" : "";
                        var helpLink = ruleEl.TryGetProperty("helpLink", out var hl) ? hl.GetString() ?? "" : "";
                        var level = ruleEl.TryGetProperty("level", out var lv) ? lv.GetString() : null;
                        var targetType = ruleEl.TryGetProperty("target", out var tg) &&
                                          tg.TryGetProperty("type", out var tt) ? tt.GetString() ?? "Server" : "Server";

                        var tags = new List<string>();
                        if (ruleEl.TryGetProperty("tags", out var tagsEl))
                            foreach (var t in tagsEl.EnumerateArray())
                                if (t.GetString() is string ts) tags.Add(ts);

                        var checkDef = new AssessmentCheckDefinition
                        {
                            CheckId = string.IsNullOrEmpty(checkId) ? displayName : checkId,
                            DisplayName = displayName,
                            Description = description,
                            Category = GetCategoryFromTags(tags),
                            Severity = MapSeverityFromLevel(level) ?? MapSeverityFromString(tags),
                            HelpLink = helpLink,
                            TargetType = targetType,
                            Remediation = ruleEl.TryGetProperty("remediation", out var r) ? r.GetString() ?? "" : "",
                            Eli5Remediation = ruleEl.TryGetProperty("eli5Remediation", out var er) ? er.GetString() ?? "" : "",
                            BusinessImpact = businessImpact,
                            ImplementationType = "Info"
                        };

                        // Walk probes to find first executable implementation
                        if (ruleEl.TryGetProperty("probes", out var probeListEl))
                        {
                            foreach (var probeEl in probeListEl.EnumerateArray())
                            {
                                // Each probe entry is either a string name or an object with "id"
                                string probeName = probeEl.ValueKind == System.Text.Json.JsonValueKind.String
                                    ? probeEl.GetString() ?? ""
                                    : probeEl.TryGetProperty("id", out var pid) ? pid.GetString() ?? "" : "";

                                if (!string.IsNullOrEmpty(probeName) && probeMap.TryGetValue(probeName, out var impl))
                                {
                                    var sql = impl.Sql ?? impl.Query;
                                    if (sql != null) { checkDef.Sql = sql; checkDef.ImplementationType = "Sql"; break; }
                                }
                            }
                        }

                        checks.Add(checkDef);
                    }

                    _logger.LogInformation("Found {RuleCount} definition rules in ruleset.json", ruleCount);
                }

                var sqlCount = checks.Count(c => c.ImplementationType == "Sql");

                _logger.LogInformation("Loaded {Count} check definitions from ruleset.json (with a SQL probe: {SqlCount}, metadata only: {InfoCount})",
                    checks.Count, sqlCount, checks.Count - sqlCount);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse ruleset.json from bundle; using built-in fallback checks.");
                checks = GetComprehensiveChecks();
                fromRuleset = false;
            }

            _cachedCheckDefs = checks;
            _cachedCheckDefById = BuildById(checks);
            _cachedFromRuleset = fromRuleset;
            return (_cachedCheckDefs, _cachedCheckDefById, _cachedFromRuleset);
        }
    }

    private static Dictionary<string, AssessmentCheckDefinition> BuildById(List<AssessmentCheckDefinition> checks) =>
        checks
            .Where(d => !string.IsNullOrEmpty(d.CheckId))
            .GroupBy(d => d.CheckId)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static string? GetStringOrJoinArray(System.Text.Json.JsonElement el) =>
        el.ValueKind == System.Text.Json.JsonValueKind.Array
            ? string.Join("\n", el.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0))
            : el.ValueKind == System.Text.Json.JsonValueKind.String ? el.GetString() : null;

    // L5 (lane assessment-low-info-recommendations-score-passed, fix round 1): the level word goes through THE display
    // mapping (AssessmentResultClassifier.MapNoteSeverity), so a ruleset rule declared Low reads "Low", never "Information".
    private static string? MapSeverityFromLevel(string? level) => level?.ToLowerInvariant() switch
    {
        "critical" or "high" => AssessmentResultClassifier.MapNoteSeverity("High"),
        "medium" or "warning" => AssessmentResultClassifier.MapNoteSeverity("Medium"),
        "low" => AssessmentResultClassifier.MapNoteSeverity("Low"),
        "information" or "info" => AssessmentResultClassifier.MapNoteSeverity("Information"),
        _ => null
    };

    private static string GetCategoryFromTags(List<string>? tags)
    {
        if (tags == null || tags.Count == 0) return "General";
        // Prefer known category tags; fall back to first tag
        var known = new[] { "Security", "Performance", "Availability", "Configuration", "BestPractices", "Information" };
        foreach (var k in known)
            if (tags.Any(t => t.Equals(k, StringComparison.OrdinalIgnoreCase))) return k;
        return tags[0];
    }

    private string MapSeverityFromString(List<string>? tags)
    {
        if (tags == null) return "Warning";

        foreach (var tag in tags)
        {
            var lowerTag = tag.ToLower();
            if (lowerTag.Contains("critical") || lowerTag.Contains("high") || lowerTag.Contains("error")) return "Error";
            if (lowerTag.Contains("medium") || lowerTag.Contains("warning")) return "Warning";
            if (lowerTag.Contains("low") || lowerTag.Contains("information") || lowerTag.Contains("info")) return "Information";
        }

        return "Warning";
    }

    private List<AssessmentCheckDefinition> GetComprehensiveChecks()
    {
        return new List<AssessmentCheckDefinition>
        {
            // Security checks
            new() { CheckId = "SEC001", DisplayName = "Mixed Mode Authentication", Category = "Security", Severity = "Error", Description = "SQL Server running with weak authentication", Sql = @"SELECT 'Mixed Mode Authentication is enabled' AS Message, @@SERVERNAME AS TargetName WHERE SERVERPROPERTY('IsMixedModeAuthentication') = 1" },
            new() { CheckId = "SEC002", DisplayName = "Public Network Access", Category = "Security", Severity = "Warning", Description = "Server is accessible via IP address", Sql = @"SELECT 'Server is accessible via IP address' AS Message, @@SERVERNAME AS TargetName WHERE EXISTS (SELECT 1 FROM sys.dm_exec_connections WHERE client_net_address LIKE '%.%.%.%')" },
            new() { CheckId = "SEC003", DisplayName = "Guest User Access", Category = "Security", Severity = "Warning", Description = "Guest user exists in user databases", Sql = @"SELECT DISTINCT 'Guest user exists in ' + d.name AS Message, d.name AS TargetName FROM sys.databases d WHERE d.name NOT IN ('master','tempdb','model','msdb') AND HAS_DBACCESS(d.name) = 1" },
            new() { CheckId = "SEC005", DisplayName = "Orphaned Users", Category = "Security", Severity = "Warning", Description = "Orphaned users exist", Sql = @"SELECT 'Orphaned user: ' + dp.name AS Message, dp.name AS TargetName FROM sys.database_principals dp LEFT JOIN sys.server_principals sp ON dp.sid = sp.sid WHERE dp.type IN ('S','U') AND sp.sid IS NULL" },
            
            // Configuration checks
            new() { CheckId = "CFG001", DisplayName = "MAXDOP Setting", Category = "Configuration", Severity = "Warning", Description = "MAXDOP is above 8. Microsoft guidance is 8 at most up to SQL Server 2014; from SQL Server 2016 a value up to 16 fits it when a NUMA node has more than 16 logical processors.", Sql = @"SELECT CASE WHEN CAST(SERVERPROPERTY('ProductMajorVersion') AS INT) >= 13 THEN 'MAXDOP is above 8: on SQL Server 2016 and later that fits Microsoft guidance only when a NUMA node has more than 16 logical processors (half the node, 16 at most)' ELSE 'MAXDOP is above 8: Microsoft guidance for this version of SQL Server is 8 at most' END AS Message, CAST(value_in_use AS VARCHAR) AS TargetName FROM sys.configurations WHERE name = 'max degree of parallelism' AND value_in_use > 8" },
            new() { CheckId = "CFG002", DisplayName = "Memory Configuration", Category = "Configuration", Severity = "Warning", Description = "Max server memory not configured", Sql = @"SELECT 'Max server memory not configured' AS Message, @@SERVERNAME AS TargetName FROM sys.configurations WHERE name = 'max server memory (mb)' AND value_in_use = 2147483647" },
            // CFG003 "SQL Server Version" (a string compare of ProductVersion against '15.0.2000') was removed by lane
            // patch-currency (2026-11-10, C7): the LatestCU row from the build catalogue (ReplaceLatestCuRows) is added on
            // the fallback path too, so the built-in would only repeat it with a wrong comparison.
            new() { CheckId = "CFG004", DisplayName = "Target Recovery Interval", Category = "Configuration", Severity = "Warning", Description = "Target recovery interval not set", Sql = @"SELECT 'Target recovery interval may be too high' AS Message, value_in_use AS TargetName FROM sys.configurations WHERE name = 'target recovery interval (seconds)' AND value_in_use > 300" },
            new() { CheckId = "CFG005", DisplayName = "SQL Server Agent", Category = "Configuration", Severity = "Warning", Description = "SQL Server Agent not running", Sql = @"SELECT 'SQL Server Agent is not running' AS Message, @@SERVERNAME AS TargetName WHERE (SELECT COUNT(*) FROM sys.dm_server_services WHERE servicename LIKE '%Agent%' AND status_desc != 'Running') > 0" },
            
            // Performance checks
            new() { CheckId = "PERF001", DisplayName = "Auto-Close", Category = "Performance", Severity = "Warning", Description = "Auto-close enabled", Sql = @"SELECT 'Auto-close is enabled' AS Message, d.name AS TargetName FROM sys.databases d WHERE d.is_auto_close_on = 1 AND d.name NOT IN ('tempdb')" },
            new() { CheckId = "PERF002", DisplayName = "Auto-Shrink", Category = "Performance", Severity = "Warning", Description = "Auto-shrink enabled", Sql = @"SELECT 'Auto-shrink is enabled' AS Message, d.name AS TargetName FROM sys.databases d WHERE d.is_auto_shrink_on = 1" },
            new() { CheckId = "PERF003", DisplayName = "VLF Count", Category = "Performance", Severity = "Information", Description = "High VLF count", Sql = @"SELECT 'High VLF count: ' + CAST(fc.Count AS VARCHAR) AS Message, d.name AS TargetName FROM sys.databases d CROSS APPLY (SELECT COUNT(*) AS Count FROM sys.dm_db_log_info(d.database_id)) fc WHERE fc.Count > 50" },
            new() { CheckId = "PERF004", DisplayName = "Index Fragmentation", Category = "Performance", Severity = "Warning", Description = "High index fragmentation", Sql = @"SELECT 'High index fragmentation on: ' + OBJECT_NAME(ips.object_id) AS Message, OBJECT_NAME(ips.object_id) AS TargetName FROM sys.dm_db_index_physical_stats(NULL, NULL, NULL, NULL, 'DETAILED') ips WHERE ips.avg_fragmentation_in_percent > 40 AND ips.page_count > 1000 AND ips.index_id > 0" },
            new() { CheckId = "PERF005", DisplayName = "Statistics", Category = "Performance", Severity = "Information", Description = "Statistics not updated recently", Sql = @"SELECT 'Statistics outdated on: ' + OBJECT_NAME(s.object_id) AS Message, OBJECT_NAME(s.object_id) AS TargetName FROM sys.objects s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.index_id) sp WHERE s.type = 'U' AND sp.last_updated < DATEADD(day, -30, GETDATE())" },
            new() { CheckId = "PERF006", DisplayName = "Missing Indexes", Category = "Performance", Severity = "Information", Description = "Missing indexes detected", Sql = @"SELECT 'Missing index on ' + OBJECT_NAME(mid.object_id) + ' - ' + mid.statement AS Message, OBJECT_NAME(mid.object_id) AS TargetName FROM sys.dm_db_missing_index_details mid WHERE mid.object_id > 0" },
            
            // Availability checks
            new() { CheckId = "AVAIL001", DisplayName = "Backup Status", Category = "Availability", Severity = "Warning", Description = "No database backups in last 7 days", Sql = @"SELECT 'No backup for: ' + d.name AS Message, d.name AS TargetName FROM sys.databases d WHERE d.state = 0 AND d.name NOT IN ('tempdb') AND NOT EXISTS (SELECT 1 FROM msdb.dbo.backupset WHERE database_name = d.name AND backup_start_date > DATEADD(day, -7, GETDATE()))" },
            new() { CheckId = "AVAIL002", DisplayName = "Recovery Model", Category = "Availability", Severity = "Information", Description = "Database not in FULL recovery model", Sql = @"SELECT 'Simple recovery model: ' + d.name AS Message, d.name AS TargetName FROM sys.databases d WHERE d.recovery_model = 3 AND d.name NOT IN ('tempdb','model')" },
            new() { CheckId = "AVAIL003", DisplayName = "Database Integrity", Category = "Availability", Severity = "Warning", Description = "Possible database corruption", Sql = @"SELECT 'Database integrity warning: ' + d.name AS Message, d.name AS TargetName FROM sys.databases d WHERE d.state != 0" },
            
            // Best Practice checks
            new() { CheckId = "BP001", DisplayName = "Heap Tables", Category = "Best Practice", Severity = "Warning", Description = "Heaps without nonclustered indexes", Sql = @"SELECT 'Heap table without nonclustered index: ' + t.name AS Message, t.name AS TargetName FROM sys.tables t INNER JOIN sys.indexes i ON t.object_id = i.object_id AND i.type = 0 WHERE t.is_ms_shipped = 0" },
            new() { CheckId = "BP002", DisplayName = "Tables Without Clustered Index", Category = "Best Practice", Severity = "Information", Description = "Tables without clustered index", Sql = @"SELECT 'Table without clustered index: ' + t.name AS Message, t.name AS TargetName FROM sys.tables t WHERE t.is_ms_shipped = 0 AND t.object_id NOT IN (SELECT object_id FROM sys.indexes WHERE type = 1)" },
            new() { CheckId = "BP003", DisplayName = "Foreign Key Indexes", Category = "Best Practice", Severity = "Warning", Description = "Foreign keys without indexes", Sql = @"SELECT 'FK without covering index: ' + fk.name AS Message, fk.name AS TargetName FROM sys.foreign_keys fk WHERE NOT EXISTS (SELECT 1 FROM sys.index_columns ic WHERE ic.object_id = fk.parent_object_id AND ic.key_ordinal > 0)" }
        };
    }

    /// <summary>
    /// Run SQL Assessment using the Microsoft SQL Assessment Engine.
    /// Falls back to custom checks if the Engine is unavailable.
    /// </summary>
    /// <param name="autoSaveCsv">
    /// Whether to auto-plant the per-server CSV in the exe's own output\ folder when the run
    /// finishes (see <see cref="MaybeSaveCsvToOutputFolderAsync"/>). Default true — unchanged
    /// behaviour for the desktop VA page's single-server (VulnerabilityAssessment.razor.cs:468)
    /// and multi-server (RunMultiServerAssessmentAsync, below) call sites, which is the file the
    /// page's own Import modal and VA File Browser glob back in. CliAuditHost's
    /// <c>--report audit-evidence</c> path passes false: it already writes its own artifacts
    /// under the operator's <c>--out</c>, and must not also plant an unrequested file beside the
    /// exe (observed defect, app-lane follow-up item 8).
    /// </param>
    /// <param name="onUploadFailed">The CALLER's own toast for a failed auto-upload of the CSV, as (title, message):
    /// INV-T1, the result of one page action reaches only that page's circuit (see ReportUploadFailure). Null = log only.</param>
    public async Task<AssessmentSummary> RunServerAssessmentAsync(
        string connectionString, string targetServer, CancellationToken ct = default, bool autoSaveCsv = true,
        Action<string, string>? onUploadFailed = null)
    {
        // INV-U5a-5 (free edition only): Microsoft Assessment never queries a server outside the allocation.
        // Census: ExecuteChecksCapGateCensusTests.
        var refusal = await SQLTriage.Data.Services.Editions.SeatRunGate.AdmitAsync(
            _seats, connectionString, targetServer, communityOnly: true, ct, _logger);
        if (refusal is not null) return new AssessmentSummary { NotRunReason = refusal };

        var rows = new List<AssessmentResult>();
        var (checkDefs, checkDefsById, fromRuleset) = GetCheckDefinitions();

        try
        {
            TotalChecksRun = 0;

            ct.ThrowIfCancellationRequested();
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            var serverName = await GetServerNameAsync(connection);
            var serverInfo = await GetServerInfoAsync(connection);

            // K10 (W5-03): the two reads above ran under SqlSessionSafety.DefaultPrefix, and its SET options are
            // session-scoped. The Microsoft assessment engine below runs on this SAME session, so the session goes
            // back to the server defaults first (READ COMMITTED, no lock timeout). An engine catalog query that
            // meets a long DDL transaction then waits, as it did before the prefix, and does not fail with
            // Msg 1222 and fall back to the built-in checks, which give different findings.
            using (var restoreSession = new SqlCommand(
                SqlSessionSafety.BuildPrefix(readUncommitted: false, lockTimeoutMs: -1) + "SET LOCK_TIMEOUT -1;", connection))
            {
                await restoreSession.ExecuteNonQueryAsync(ct);
            }

            _logger.LogInformation("Running SQL Assessment Engine against {Server}...", LogAnon.S(serverName));

            // ── Primary path: use the Microsoft SQL Assessment Engine ────────
            bool engineSucceeded = false;
            string engineFailure = "";
            try
            {
                var serverConn = new Microsoft.SqlServer.Management.Common.ServerConnection(connection);
                var smoServer = new Microsoft.SqlServer.Management.Smo.Server(serverConn);

                // GetAssessmentResults is an extension method on SqlSmoObject.
                // Run server-level checks first, then database-level checks in parallel batches.
                // Each parallel task gets its own SqlConnection since SMO objects are not thread-safe.
                const int dbBatchSize = 4;

                // Server-level assessment + enumerate database names (sequential, shared connection)
                var (serverResults, dbNames, dbNotRun) = await Task.Run(() =>
                {
                    var sr = smoServer.GetAssessmentResults().ToList();
                    smoServer.SetDefaultInitFields(typeof(Microsoft.SqlServer.Management.Smo.Database), "Status", "IsSystemObject", "IsAccessible");
                    var (names, notRun) = PartitionDatabases(
                        smoServer.Databases.Cast<Microsoft.SqlServer.Management.Smo.Database>()
                            .Select(db => (db.Name, db.IsSystemObject, db.Status, db.IsAccessible)));
                    return (sr, names, notRun);
                });

                _logger.LogInformation("Running database assessments for {Count} databases (parallel batch={Batch})", dbNames.Count, dbBatchSize);

                // Parallel database assessments — each task owns its own connection
                var semaphore = new SemaphoreSlim(dbBatchSize);
                var dbTasks = dbNames.Select(dbName => AssessDatabaseAsync(dbName, semaphore, name =>
                {
                    using var dbConn = new SqlConnection(connectionString);
                    dbConn.Open();
                    var dbSvrConn = new Microsoft.SqlServer.Management.Common.ServerConnection(dbConn);
                    var dbSmo = new Microsoft.SqlServer.Management.Smo.Server(dbSvrConn);
                    var database = dbSmo.Databases[name];
                    return database?.GetAssessmentResults().ToList();
                }, _logger, ct));

                var dbResultSets = (await Task.WhenAll(dbTasks)).ToList();

                var engineResults = serverResults;
                foreach (var dbSet in dbResultSets)
                    engineResults.AddRange(dbSet.Results);
                engineSucceeded = true;

                _logger.LogInformation("Assessment Engine returned {Count} results (server + databases)", engineResults.Count);

                rows.AddRange(ScoreEngineResults(engineResults, checkDefsById, _logger));

                // Log a summary of engine checks not covered by ruleset.json (visible in app-.log at Debug level)
                var noRulesetIds = rows
                    .Where(res => string.IsNullOrEmpty(res.SqlQuery) && string.IsNullOrEmpty(res.ImplementationType))
                    .Select(res => res.CheckId)
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();
                if (noRulesetIds.Count > 0)
                    _logger.LogInformation(
                        "{Count} engine check(s) have no ruleset.json entry (SqlQuery unavailable): {Ids}",
                        noRulesetIds.Count, string.Join(", ", noRulesetIds));

                // A database skipped before the engine (offline, suspect, no access: DatabaseSkipReason) joins the same
                // set, so the loop below stays the ONLY site that emits a database not-run row.
                dbResultSets.AddRange(dbNotRun);

                // A database the engine never assessed is a NOT-RUN row naming it and why (I1), never a silent gap
                // that reads as "that database was clean".
                foreach (var dbSet in dbResultSets)
                    if (dbSet.NotRunReason is { } why)
                        rows.Add(DatabaseNotRunRow(serverName, dbSet.Database, why));
            }
            catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
            catch (Exception engineEx)
            {
                _logger.LogWarning(engineEx, "Assessment Engine failed, falling back to custom checks");
                engineFailure = SafeErrorText.ForResult(engineEx, _logger); // INV-RA: printed into every not-run row (exported); twin found after the 76a63de8 merge
            }

            // ── Fallback path ────────────────────────────────────────────────
            if (!engineSucceeded)
                rows.AddRange(await RunFallbackAsync(
                    checkDefs, fromRuleset, engineFailure, serverName,
                    check => SqlCheckExecutor.RunAsync(connection, check, serverName, _logger), _logger));

            // INVARIANT (lane patch-currency, E1-E7): the patch level comes from the ONE build reference, never the engine's
            // embedded LatestCU range. Every LatestCU row the engine (or the fallback's not-run list) produced is removed
            // and ONE catalogue row for this server is added, on the engine path and the fallback path alike (E6: it needs
            // no engine, only the version GetServerInfoAsync read).
            var patch = _buildCatalogue is null
                ? BuildCatalogueService.DescribeNoCatalogue()
                : _buildCatalogue.DescribeServer(serverInfo.ProductVersion, serverInfo.EngineEdition);
            rows = ReplaceLatestCuRows(rows, patch, serverName);

            // Supplement with DMV-based missing index audit
            await RunMissingIndexAuditAsync(connectionString, serverName, rows);

            // Stamp every result with the server identity gathered at the start
            foreach (var r in rows)
            {
                r.ThisServer = serverInfo.ThisServer;
                r.ThisDomain = serverInfo.ThisDomain;
                r.IsSQLAzure = serverInfo.IsSQLAzure;
                r.IsSQLMI = serverInfo.IsSQLMI;
                r.UTCDateTime = serverInfo.UTCDateTime;
            }

            // I2: every count is derived from the rows, here and at every recount site.
            var summary = AssessmentSummary.FromResults(rows);
            TotalChecksRun = summary.TotalChecks;

            await MaybeSaveCsvToOutputFolderAsync(summary, serverName, autoSaveCsv, onUploadFailed);

            _logger.LogInformation("Assessment complete. Total: {Total}, Passed: {PassCount}, Failed: {FailCount}, Not run: {NotRun}",
                summary.TotalChecks, summary.PassedChecks, summary.FailedChecks, summary.NotRunChecks);
            return summary;
        }
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct)) { CancellationClassifier.LogCoincident(_logger, cex); throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running SQL Vulnerability Assessment");
            throw;
        }
    }

    /// <summary>
    /// THE scoring seam for Microsoft Assessment engine results (server and database alike): every result goes through
    /// <see cref="AssessmentResultClassifier.Classify"/>, so an <c>IAssessmentError</c> (a probe that failed or was
    /// refused) is a NOT-RUN row with the engine's own message, never a pass (invariant I1). Internal and static so the
    /// armed live test <c>AssessmentProbeErrorLiveTests</c> scores the REAL engine's results through the very method
    /// RunServerAssessmentAsync calls. Unit cover: <c>AssessmentResultClassifierTests</c>.
    /// </summary>
    internal static List<AssessmentResult> ScoreEngineResults(
        IReadOnlyList<IAssessmentResult> engineResults,
        IReadOnlyDictionary<string, AssessmentCheckDefinition> checkDefsById,
        ILogger logger)
    {
        var rows = new List<AssessmentResult>(engineResults.Count);
        foreach (var r in engineResults)
        {
            // r.Check's metadata is read by reflection, unchanged from before this lane; only the verdict moved to
            // the typed classifier.
            var check = (object?)r?.Check;
            string Prop(string name) => check?.GetType().GetProperty(name)?.GetValue(check)?.ToString() ?? "";
            var checkId = Prop("Id");
            if (checkId.Length == 0) checkId = check?.ToString() ?? "";
            var displayId = Prop("DisplayId");
            var displayName = Prop("DisplayName");
            if (displayName.Length == 0) displayName = Prop("Name");
            if (displayName.Length == 0) displayName = checkId;
            var description = Prop("Description");
            var remediation = Prop("Remediation");
            if (remediation.Length == 0) remediation = Prop("FixScript");
            if (remediation.Length == 0) remediation = Prop("RemediationScript");
            var tags = check?.GetType().GetProperty("Tags")?.GetValue(check);
            var category = tags is System.Collections.IEnumerable tagEnum
                                ? string.Join(", ", tagEnum.Cast<object>().Take(3).Select(t => t.ToString()))
                                : "";

            var verdict = AssessmentResultClassifier.Classify(r!);
            if (verdict.Outcome == AssessmentOutcome.NotRun)
                logger.LogWarning("Assessment rule [{CheckId}] did not run: {Reason}", checkId, verdict.Message);
            else
                logger.LogDebug("Result [{CheckId}] severity={Raw} -> {Outcome}", checkId, verdict.RawSeverity, verdict.Outcome);

            var foundInRuleset = checkDefsById.TryGetValue(checkId, out var defForResult);
            if (!foundInRuleset)
                logger.LogDebug("Engine check not in ruleset.json: [{CheckId}] \"{DisplayName}\" tags={Category}",
                    checkId, displayName, category);

            rows.Add(new AssessmentResult
            {
                CheckId = checkId,
                DisplayId = displayId,
                DisplayName = displayName,
                Message = verdict.Message,
                Severity = verdict.Severity,
                TargetName = r?.TargetPath ?? "",
                TargetType = r?.TargetType.ToString() ?? "",
                Category = category,
                Description = description,
                Remediation = remediation,
                HelpLink = verdict.HelpLink,
                Status = AssessmentResultClassifier.StatusFor(verdict.Outcome),
                RawSeverity = verdict.RawSeverity,
                SqlQuery = defForResult?.Sql ?? "",
                ImplementationType = defForResult?.ImplementationType ?? ""
            });
        }
        return rows;
    }

    /// <summary>One database's engine run, or why it did not run.</summary>
    internal readonly record struct DatabaseAssessment(string Database, List<IAssessmentResult> Results, string? NotRunReason);

    internal const string DatabaseStoppedReason = "the run was stopped before this database was assessed";
    internal const string DatabaseVanishedReason = "the database was not found when its assessment started";
    internal const string DatabaseOfflineReason = "the database is offline";
    internal const string DatabaseSuspectReason = "the database is suspect";
    internal const string DatabaseEmergencyReason = "the database is in emergency mode";
    internal const string DatabaseRecoveryPendingReason = "the database is in recovery pending";
    internal const string DatabaseRecoveringReason = "the database is recovering";
    internal const string DatabaseRestoringReason = "the database is restoring";
    internal const string DatabaseShutdownReason = "the database is shut down";
    internal const string DatabaseNotOnlineReason = "the database is not online";
    internal const string DatabaseNoAccessReason = "this login cannot open the database";

    /// <summary>
    /// Why a non-system database is NOT handed to the engine, or null to assess it. INVARIANT: every non-system
    /// database on the server is either assessed or carries exactly one not-run row that names it and says why; no
    /// database is dropped by a status comparison. <see cref="Microsoft.SqlServer.Management.Smo.DatabaseStatus"/> is a
    /// [Flags] enum (an auto-closed database reads Normal|AutoClosed, a standby one Normal|Standby), so every test here
    /// is a flag test, never equality. Fixed ladder, first match wins: a bad state names that state; no Normal flag
    /// fails closed as not online; then a database this login cannot open. Unit cover:
    /// <c>SqlAssessmentDatabasePartitionTests</c>; live: <c>AssessmentSkippedDatabaseLiveTests</c>.
    /// </summary>
    internal static string? DatabaseSkipReason(Microsoft.SqlServer.Management.Smo.DatabaseStatus status, bool isAccessible)
    {
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Offline) != 0) return DatabaseOfflineReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Suspect) != 0) return DatabaseSuspectReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.EmergencyMode) != 0) return DatabaseEmergencyReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.RecoveryPending) != 0) return DatabaseRecoveryPendingReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Recovering) != 0) return DatabaseRecoveringReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Restoring) != 0) return DatabaseRestoringReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Shutdown) != 0) return DatabaseShutdownReason;
        if ((status & Microsoft.SqlServer.Management.Smo.DatabaseStatus.Normal) == 0) return DatabaseNotOnlineReason;
        if (!isAccessible) return DatabaseNoAccessReason;
        return null;
    }

    /// <summary>
    /// Splits the server's databases (invariant at <see cref="DatabaseSkipReason"/>): a system database goes in
    /// neither list; every other database goes in exactly one, <c>Assess</c> or <c>NotRun</c> with its reason.
    /// </summary>
    internal static (List<string> Assess, List<DatabaseAssessment> NotRun) PartitionDatabases(
        IEnumerable<(string Name, bool IsSystemObject, Microsoft.SqlServer.Management.Smo.DatabaseStatus Status, bool IsAccessible)> databases)
    {
        var assess = new List<string>();
        var notRun = new List<DatabaseAssessment>();
        foreach (var (name, isSystemObject, status, isAccessible) in databases)
        {
            if (isSystemObject) continue;
            var reason = DatabaseSkipReason(status, isAccessible);
            if (reason is null) assess.Add(name);
            else notRun.Add(new DatabaseAssessment(name, new List<IAssessmentResult>(), reason));
        }
        return (assess, notRun);
    }

    /// <summary>
    /// One database's assessment under the batch gate. Each way the engine can fail to assess a database returns a
    /// NotRunReason (I1): the run stopped before it started, the database gone (the
    /// <paramref name="assess"/> delegate returns null), or the call threw. Before this lane all three returned an
    /// empty list, so an unread database was indistinguishable from a clean one. Unit cover:
    /// <c>AssessmentResultClassifierTests</c> (all three branches).
    /// </summary>
    internal static async Task<DatabaseAssessment> AssessDatabaseAsync(
        string dbName, SemaphoreSlim gate, Func<string, List<IAssessmentResult>?> assess, ILogger logger, CancellationToken ct)
    {
        // Not WaitAsync(ct): a stopped run still drains through the check below, which records each database it never
        // started as not run. (Before this lane a cancel while waiting threw out of Task.WhenAll, the whole engine run
        // was treated as failed, and its server results were discarded.)
        await gate.WaitAsync();
        try
        {
            // SMO GetAssessmentResults can't be aborted mid-call; the most we
            // can do is not start the assessment for a database not yet begun.
            if (ct.IsCancellationRequested)
                return new DatabaseAssessment(dbName, new List<IAssessmentResult>(), DatabaseStoppedReason);
            var results = await Task.Run(() => assess(dbName));
            if (results == null)
                return new DatabaseAssessment(dbName, new List<IAssessmentResult>(), DatabaseVanishedReason);
            return new DatabaseAssessment(dbName, results, null);
        }
        catch (Exception dbEx)
        {
            logger.LogWarning("DB assessment did not run for {Db}: {Msg}", dbName, dbEx.Message);
            return new DatabaseAssessment(dbName, new List<IAssessmentResult>(), SafeErrorText.ForResult(dbEx, logger)); // INV-RA P1 (stage-2 twin): the assessment CSV
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The engine's patch-level rule id, kept for the catalogue row so reports, CSV exports and history keep their key.</summary>
    internal const string LatestCuCheckId = "LatestCU";

    /// <summary>
    /// E1-E7 (lane patch-currency): removes every row whose CheckId is <see cref="LatestCuCheckId"/> (keyed on the id, never
    /// on its Status) and adds ONE row built from <paramref name="patch"/>, the words BuildCatalogueService.Describe produced
    /// for this server. Behind: a finding (Status Failed, severity "Warning", the engine rule's own Medium level). An exact
    /// build, 0 behind, on a fresh reference: an INFORMATIONAL row (C4: a lookup is not an engine evaluation, so never
    /// Passed, I1). Anything the reference cannot vouch for (stale, undated, newer, not exact, cloud-managed, unknown, the
    /// version unread, the reference missing): a NOT-RUN row with the reason. The message carries the detected build, so
    /// MergeResults keeps one row per distinct build and branch (E7). Unit cover: BuildCatalogueServiceTests (E rows).
    /// </summary>
    internal static List<AssessmentResult> ReplaceLatestCuRows(List<AssessmentResult> rows, BuildDescription patch, string serverName)
    {
        var kept = rows.Where(r => !string.Equals(r.CheckId, LatestCuCheckId, StringComparison.OrdinalIgnoreCase)).ToList();
        kept.Add(LatestCuRow(patch, serverName));
        return kept;
    }

    internal static AssessmentResult LatestCuRow(BuildDescription patch, string serverName)
    {
        var target = $"Server[@Name='{serverName}']";
        var name = BuildCatalogueService.Wording.CheckDisplayName;
        var about = BuildCatalogueService.Wording.CheckDescription;
        if (patch.Verdict is not (PatchVerdict.Behind or PatchVerdict.NoNewerKnown))
            return AssessmentResultClassifier.NotRunRow(LatestCuCheckId, name, patch.EngineMessage, target, "Server",
                BuildCatalogueService.Wording.CheckCategory, about);
        var behind = patch.Verdict == PatchVerdict.Behind;
        return new AssessmentResult
        {
            CheckId = LatestCuCheckId,
            DisplayId = LatestCuCheckId,
            DisplayName = name,
            Message = patch.EngineMessage,
            Severity = behind ? AssessmentResultClassifier.MapNoteSeverity("Medium") : "Information",
            RawSeverity = behind ? "Medium" : "Information",
            TargetName = target,
            TargetType = "Server",
            Category = BuildCatalogueService.Wording.CheckCategory,
            Description = about,
            Status = AssessmentResultClassifier.StatusFor(behind ? AssessmentOutcome.Fail : AssessmentOutcome.Info),
        };
    }

    /// <summary>The not-run row for a database the engine never assessed.</summary>
    internal static AssessmentResult DatabaseNotRunRow(string serverName, string dbName, string reason) =>
        AssessmentResultClassifier.NotRunRow(
            checkId: "DatabaseAssessment",
            displayName: $"Database assessment: {dbName}",
            message: $"Microsoft SQL Assessment did not run for database {dbName}: {reason}",
            targetName: $"Server[@Name='{serverName}']/Database[@Name='{dbName}']",
            targetType: "Database");

    /// <summary>
    /// The engine-failure path (C4, C5). With a ruleset in the bundle, NOTHING from the ruleset is executed and no
    /// built-in check is added: every ruleset definition becomes ONE not-run row carrying the engine's failure. Ruleset
    /// probes return DATA that a rule condition evaluates, so "any row = Failed, zero rows = Passed" was meaningless both
    /// ways (P7). With no ruleset (free tier) the built-in checks run through <paramref name="runSql"/>; one that throws
    /// is a not-run row targeting the SQL server, never a pass. Unit cover: <c>AssessmentResultClassifierTests</c>.
    /// </summary>
    internal static async Task<List<AssessmentResult>> RunFallbackAsync(
        IReadOnlyList<AssessmentCheckDefinition> checkDefs, bool fromRuleset, string engineFailure, string serverName,
        Func<AssessmentCheckDefinition, Task<CheckExecutionResult>> runSql, ILogger logger)
    {
        var rows = new List<AssessmentResult>();
        var serverTarget = $"Server[@Name='{serverName}']";
        if (fromRuleset)
        {
            foreach (var check in checkDefs)
                rows.Add(AssessmentResultClassifier.NotRunRow(
                    check.CheckId, check.DisplayName,
                    $"Microsoft SQL Assessment engine did not run on this server: {engineFailure}",
                    serverTarget, check.TargetType, check.Category, check.Description, check.HelpLink));
            return rows;
        }

        foreach (var check in checkDefs)
        {
            try
            {
                var execResult = await runSql(check);
                rows.AddRange(execResult.Results);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error running {CheckId}", check.CheckId);
                rows.Add(AssessmentResultClassifier.NotRunRow(
                    check.CheckId, check.DisplayName, $"Check error: {SafeErrorText.ForResult(ex, logger, FixContext.OwnLimitQuery)}", // INV-RA: exported (SQL Assessment CSV)
                    serverName, check.TargetType, check.Category, check.Description, check.HelpLink));
            }
        }
        return rows;
    }

    /// <summary>
    /// Queries sys.dm_db_missing_index_details to surface missing indexes with CREATE INDEX DDL.
    /// Called as a supplementary pass after the main Assessment Engine run. When the read fails the audit is a NOT-RUN
    /// row saying so (I1), never silence; unit cover: <c>AssessmentResultClassifierTests</c>.
    /// </summary>
    internal async Task RunMissingIndexAuditAsync(string connectionString, string serverName, List<AssessmentResult> rows)
    {
        try
        {
            const string sql = @"
SELECT
    d.index_handle                       AS IndexHandle,
    d.database_id,
    DB_NAME(d.database_id)               AS DatabaseName,
    OBJECT_SCHEMA_NAME(d.object_id, d.database_id) AS SchemaName,
    d.object_id,
    OBJECT_NAME(d.object_id, d.database_id) AS TableName,
    d.equality_columns,
    d.inequality_columns,
    d.included_columns,
    gs.avg_user_impact                   AS AvgImpact,
    gs.unique_compiles                   AS Compiles,
    gs.user_seeks + gs.user_scans        AS UsageCount
FROM sys.dm_db_missing_index_details  d
JOIN sys.dm_db_missing_index_groups   g  ON d.index_handle = g.index_handle
JOIN sys.dm_db_missing_index_group_stats gs ON g.index_group_handle = gs.group_handle
WHERE d.database_id > 4                 -- exclude system DBs
ORDER BY gs.avg_user_impact DESC;";

            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            // S-1: same session-safety preamble the check lane uses — this reads three DMVs on a
            // live server and must not take shared locks or wait indefinitely behind DDL.
            var pending = new List<(int? Handle, int? DatabaseId, int? ObjectId, string? RawDb, string? RawSchema, string? RawTable, string Eq, string Ineq, string Inc, double Impact, long Usage)>();
            // Fixed probe timeout (D4 allow-list, CheckTimeoutCensusTests): the first of the audit's two missing-index DMV reads, not a corpus check.
            using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, conn) { CommandTimeout = 30 })
            using (var reader = await cmd.ExecuteReaderAsync())
            {
                var handleOrd = reader.GetOrdinal("IndexHandle");
                var dbIdOrd = reader.GetOrdinal("database_id");
                var objectIdOrd = reader.GetOrdinal("object_id");
                var dbOrd = reader.GetOrdinal("DatabaseName");
                var schemaOrd = reader.GetOrdinal("SchemaName");
                var tableOrd = reader.GetOrdinal("TableName");
                var eqOrd = reader.GetOrdinal("equality_columns");
                var ineqOrd = reader.GetOrdinal("inequality_columns");
                var incOrd = reader.GetOrdinal("included_columns");
                var impactOrd = reader.GetOrdinal("AvgImpact");
                var usageOrd = reader.GetOrdinal("UsageCount");

                while (await reader.ReadAsync())
                {
                    int? handle = reader.IsDBNull(handleOrd) ? null : Convert.ToInt32(reader.GetValue(handleOrd));
                    int? databaseId = reader.IsDBNull(dbIdOrd) ? null : Convert.ToInt32(reader.GetValue(dbIdOrd));
                    int? objectId = reader.IsDBNull(objectIdOrd) ? null : Convert.ToInt32(reader.GetValue(objectIdOrd));
                    string? rawDb = reader.IsDBNull(dbOrd) ? null : reader.GetValue(dbOrd)?.ToString();
                    string? rawSchema = reader.IsDBNull(schemaOrd) ? null : reader.GetValue(schemaOrd)?.ToString();
                    string? rawTable = reader.IsDBNull(tableOrd) ? null : reader.GetValue(tableOrd)?.ToString();
                    var eq = reader.IsDBNull(eqOrd) ? "" : reader.GetValue(eqOrd)?.ToString() ?? "";
                    var ineq = reader.IsDBNull(ineqOrd) ? "" : reader.GetValue(ineqOrd)?.ToString() ?? "";
                    var inc = reader.IsDBNull(incOrd) ? "" : reader.GetValue(incOrd)?.ToString() ?? "";
                    var impact = reader.IsDBNull(impactOrd) ? 0.0 : Convert.ToDouble(reader.GetValue(impactOrd));
                    var usage = reader.IsDBNull(usageOrd) ? 0L : Convert.ToInt64(reader.GetValue(usageOrd));

                    pending.Add((handle, databaseId, objectId, rawDb, rawSchema, rawTable, eq, ineq, inc, impact, usage));
                }
            }

            if (pending.Count == 0)
                return;

            var columnsByHandle = new Dictionary<int, (List<string> Keys, List<string> Includes)>();
            foreach (var p in pending)
            {
                if (p.Handle is int h && !columnsByHandle.ContainsKey(h))
                    columnsByHandle[h] = (new List<string>(), new List<string>());
            }

            if (columnsByHandle.Count > 0)
            {
                await ReadMissingIndexColumnsOrClearAsync(async () =>
                {
                    // Fixed probe timeout (D4 allow-list, CheckTimeoutCensusTests): the second of the audit's two missing-index DMV reads, the column lists, not a corpus check.
                    using var colCmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + IndexAnalysisService.MissingIndexColumnsSql, conn) { CommandTimeout = 30 };
                    using var colReader = await colCmd.ExecuteReaderAsync();
                    while (await colReader.ReadAsync())
                    {
                        if (colReader.IsDBNull(0)) continue;
                        var h = Convert.ToInt32(colReader.GetValue(0));
                        if (!columnsByHandle.TryGetValue(h, out var cols)) continue;
                        // A row it cannot place throws: ReadMissingIndexColumnsOrClearAsync below clears every list.
                        IndexAnalysisService.AddMissingIndexColumn(
                            colReader.IsDBNull(1) ? null : colReader.GetValue(1)?.ToString(),
                            colReader.IsDBNull(2) ? null : colReader.GetValue(2)?.ToString(),
                            cols.Keys,
                            cols.Includes);
                    }
                }, columnsByHandle, _logger);
            }

            foreach (var p in pending)
            {
                var (db, table) = MissingIndexDisplayNames(p.RawDb, p.RawTable, p.DatabaseId, p.ObjectId);
                IReadOnlyList<string>? keys = null;
                IReadOnlyList<string>? includes = null;
                if (p.Handle is int h && columnsByHandle.TryGetValue(h, out var cols))
                {
                    keys = cols.Keys;
                    includes = cols.Includes;
                }

                var remediation = BuildMissingIndexRemediation(
                    new IndexTarget(p.RawDb, p.RawSchema, p.RawTable),
                    keys,
                    includes);

                // L5 (fix round 1): one level, and its display word from THE mapping (impact under 40 is Low, so it reads
                // "Low"; it read "Information" before, the word of an informational row).
                var rawLevel = p.Impact >= 80 ? "High" : p.Impact >= 40 ? "Medium" : "Low";
                var result = new AssessmentResult
                {
                    CheckId = "MissingIndex",
                    DisplayId = "MissingIndex",
                    DisplayName = $"Missing Index on {db}.{table}",
                    Message = $"Missing index on {db}.{table} (Impact: {p.Impact:F4}%, Usage: {p.Usage:N0})",
                    Severity = AssessmentResultClassifier.MapNoteSeverity(rawLevel),
                    TargetName = $"Database[@Name='{db}']/Table[@Name='{table}']",
                    TargetType = "Table",
                    Category = "Performance, Indexes",
                    Description = $"SQL Server identified a missing index on {db}.{table} with average query impact {p.Impact:F2}%. Equality: {p.Eq}. Inequality: {p.Ineq}. Includes: {p.Inc}.",
                    Remediation = remediation,
                    Status = "Failed",
                    RawSeverity = rawLevel
                };

                rows.Add(result);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Missing-index audit did not run: {Msg}", ex.Message);
            rows.Add(AssessmentResultClassifier.NotRunRow(
                checkId: "MissingIndex",
                displayName: "Missing-index audit",
                message: $"Missing-index audit did not run: {SafeErrorText.ForResult(ex, _logger)}", // INV-RA (twin of the per-check row above)
                targetName: $"Server[@Name='{serverName}']",
                targetType: "Server",
                category: "Performance, Indexes"));
        }
    }

    /// <summary>
    /// Runs the column-list read. Invariant: a failure of that read never loses the findings and never leaves a partial
    /// key list. On any failure but cancellation it logs a warning and empties every list, so each finding keeps its row
    /// and <see cref="BuildMissingIndexRemediation"/> refuses it, because a half key list must never build a statement.
    /// Cancellation goes on to the audit's own catch. Pinned by
    /// SqlAssessmentServiceTests.ReadMissingIndexColumnsOrClear_ReadThrowsAfterAKey_ClearsEveryListAndDoesNotRethrow.
    /// </summary>
    internal static async Task ReadMissingIndexColumnsOrClearAsync(
        Func<Task> readColumns,
        Dictionary<int, (List<string> Keys, List<string> Includes)> columnsByHandle,
        ILogger logger)
    {
        try
        {
            await readColumns();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Missing-index column read failed; every suggestion in this run keeps its finding and offers no script");
            foreach (var cols in columnsByHandle.Values)
            {
                cols.Keys.Clear();
                cols.Includes.Clear();
            }
        }
    }

    /// <summary>
    /// The names a missing-index row shows: the DMV's name, or its id when the name came back NULL. A database name
    /// never stands in for a table. Display only; the index target keeps the raw NULLs, so the row is refused.
    /// Pinned by SqlAssessmentServiceTests.MissingIndexDisplayNames_UsesTheIdWhenANameIsNull_NeverTheDatabaseForTheTable.
    /// </summary>
    internal static (string Db, string Table) MissingIndexDisplayNames(string? rawDb, string? rawTable, int? databaseId, int? objectId)
    {
        var db = rawDb ?? (databaseId is int d ? $"database id {d}" : "database id unknown");
        var table = rawTable ?? (objectId is int o ? $"object id {o}" : "object id unknown");
        return (db, table);
    }

    private async Task<string> GetServerNameAsync(SqlConnection connection)
    {
        try
        {
            using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + "SELECT @@SERVERNAME", connection);
            var result = await cmd.ExecuteScalarAsync();
            return result?.ToString() ?? "Unknown";
        }
        catch
        {
            return "Unknown";
        }
    }

    private record ServerInfo(string? ThisServer, string? ThisDomain, bool IsSQLAzure, bool IsSQLMI, string UTCDateTime,
        string? ProductVersion = null, int? EngineEdition = null);

    private async Task<ServerInfo> GetServerInfoAsync(SqlConnection connection)
    {
        const string sql = @"
DECLARE @ThisDomain [NVARCHAR](100);
DECLARE @dynamicSQL NVARCHAR(4000);
DECLARE @IsSQLAzure BIT = 0;
DECLARE @IsSQLMI    BIT = 0;
IF (SELECT ServerProperty('EngineEdition')) = 5 SET @IsSQLAzure = 1;
IF (SELECT ServerProperty('EngineEdition')) = 8 SET @IsSQLMI    = 1;

DECLARE @ThisServer [NVARCHAR](500);
DECLARE @CharToCheck [NVARCHAR](5) = CHAR(92);

IF (SELECT CHARINDEX(@CharToCheck, @@SERVERNAME)) > 0
    SELECT @ThisServer = @@SERVERNAME;
IF (SELECT CHARINDEX(@CharToCheck, @@SERVERNAME)) = 0
    SELECT @ThisServer = CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS [NVARCHAR](500));
IF @IsSQLAzure = 1 OR @IsSQLMI = 1
    SELECT @ThisServer = REPLACE(@@SERVERNAME, '', '');

IF @IsSQLAzure = 0 OR @IsSQLMI = 0
BEGIN
    BEGIN TRY
        DECLARE @ThisDomainTable TABLE (ThisDomain [NVARCHAR](100));
        SET @dynamicSQL = N'
DECLARE @ThisDomain [NVARCHAR](100);
EXEC master.dbo.xp_regread ''HKEY_LOCAL_MACHINE'', ''SYSTEM\CurrentControlSet\services\Tcpip\Parameters'', N''Domain'', @ThisDomain OUTPUT;
SELECT @ThisDomain;';
        INSERT @ThisDomainTable EXEC sp_executesql @dynamicSQL;
        SELECT @ThisDomain = ThisDomain FROM @ThisDomainTable;
    END TRY
    BEGIN CATCH
        -- Silently ignore (Azure / permission denied)
    END CATCH
END

IF @IsSQLAzure = 1 OR @IsSQLMI = 1
    SELECT @ThisDomain = RIGHT(SYSTEM_USER, LEN(SYSTEM_USER) - CHARINDEX('@', SYSTEM_USER));

SET @ThisDomain = ISNULL(@ThisDomain, DEFAULT_DOMAIN());

SELECT @ThisDomain   [ThisDomain],
       @ThisServer   [ThisServer],
       @IsSQLAzure   [IsSQLAzure],
       @IsSQLMI      [IsSQLMI],
       CONVERT(VARCHAR, GETUTCDATE(), 120) [UTCDateTime],
       CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(32)) [ProductVersion],
       CAST(SERVERPROPERTY('EngineEdition') AS int) [EngineEdition];";

        try
        {
            // S-1: same session-safety preamble the check lane uses (see BuildMissingIndexesAsync).
            // Fixed probe timeout (D4 allow-list, CheckTimeoutCensusTests): the server-identity header read, not a corpus check.
            using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, connection) { CommandTimeout = 30 };
            using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new ServerInfo(
                    reader["ThisServer"]?.ToString(),
                    reader["ThisDomain"]?.ToString(),
                    Convert.ToBoolean(reader["IsSQLAzure"]),
                    Convert.ToBoolean(reader["IsSQLMI"]),
                    reader["UTCDateTime"]?.ToString() ?? DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                    reader["ProductVersion"] is string pv ? pv : null,
                    reader["EngineEdition"] is int ee ? ee : null
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetServerInfoAsync failed — server identity will be omitted");
        }
        return new ServerInfo(null, null, false, false, DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    internal static string BuildMissingIndexRemediation(
        IndexTarget target,
        IReadOnlyList<string>? keyColumns,
        IReadOnlyList<string>? includeColumns = null)
    {
        var built = IndexDdl.FormatCreateIndex(target, keyColumns, includeColumns);
        if (!built.Ok)
            return "Script not offered: " + built.RefusalText;

        // The statement first: a short client display clamps this text, and must never show advice cut mid-sentence.
        return $"{built.Script!.Statement}\n\n{built.Script.AdviceText}";
    }

    /// <summary>
    /// The first paragraph of a missing-index remediation, up to the first blank line (the whole text when it has none):
    /// the statement or the refusal sentence, whole. Pinned by
    /// SqlAssessmentServiceTests.MissingIndexFirstParagraph_ReturnsTheStatementOrRefusalWhole and, for a row imported from
    /// the CSV, SqlAssessmentServiceTests.BriefingRecommendation_ARowImportedFromTheCsv_ShowsTheStatementAlone.
    /// </summary>
    internal static string MissingIndexFirstParagraph(string remediation)
    {
        var text = remediation ?? "";
        var lf = text.IndexOf("\n\n", StringComparison.Ordinal);
        var crlf = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var end = lf < 0 ? crlf : crlf < 0 ? lf : Math.Min(lf, crlf);
        // A row imported from the audit's own CSV: EscapeCsv turned the blank line into two spaces. Only a text with no
        // line break is that row, so a name holding these characters never cuts a statement that still has its blank line.
        var collapsed = text.IndexOf(";  Prerequisites: ", StringComparison.Ordinal);
        if (end < 0 && collapsed >= 0) end = collapsed + 1;
        return end < 0 ? text : text.Substring(0, end);
    }

    internal const int BriefingStatementCap = 240; // AssessmentPdf.cs:1099 clamps the top finding at 240, :1281 the card at 320.

    /// <summary>
    /// The Executive Briefing's recommendation for a row. Invariant: a short client display (the PDF clamps this text) never
    /// shows a cut missing-index statement or advice cut mid-sentence: it shows the statement or refusal whole, or, past
    /// <see cref="BriefingStatementCap"/>, one sentence saying where to read it whole. Other rows are unchanged. Pinned by
    /// SqlAssessmentServiceTests.BriefingRecommendation_MissingIndexRowShowsTheFirstParagraph_OtherRowsUnchanged,
    /// SqlAssessmentServiceTests.BriefingRecommendation_AStatementPastTheCap_IsNeverCut and, for the page's call,
    /// SqlAssessmentServiceTests.TheAuditAndTheBriefingGoThroughTheHelpers.
    /// </summary>
    internal static string BriefingRecommendation(AssessmentResult r)
    {
        if (!string.IsNullOrWhiteSpace(r.Remediation))
        {
            if (!string.Equals(r.CheckId, "MissingIndex", StringComparison.OrdinalIgnoreCase))
                return r.Remediation;
            var first = MissingIndexFirstParagraph(r.Remediation);
            return first.Length <= BriefingStatementCap
                ? first
                : "The suggested index statement is too long for this page. Read it whole in the CSV export or the remediation script.";
        }
        return !string.IsNullOrWhiteSpace(r.Description) ? r.Description : r.Message;
    }

    internal static void AppendCommentedAction(System.Text.StringBuilder sb, string remediationText) =>
        AppendCommentedField(sb, "-- Action : ", remediationText);

    /// <summary>
    /// Writes server-supplied text as T-SQL comment lines, whatever line breaks it holds (\n, \r\n, a lone \r, or
    /// VT, FF, NEL, LS, PS, which an editor or client may break a line on). <paramref name="prefix"/> is a 12-character
    /// comment label; later lines align under it.
    /// Pinned by SqlAssessmentServiceTests.GenerateRemediationScript_LineBreaksInServerText_StayCommentedInEveryField.
    /// </summary>
    internal static void AppendCommentedField(System.Text.StringBuilder sb, string prefix, string text)
    {
        var normalized = System.Text.RegularExpressions.Regex.Replace(text ?? "", "\r\n|[\r\n\v\f\u0085\u2028\u2029]", "\n");
        var lines = normalized.Split('\n');
        sb.AppendLine(prefix + lines[0]);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            sb.AppendLine(line.Length == 0 ? "-- " : $"--          {line}");
        }
    }

    private static void AppendFindingFields(System.Text.StringBuilder sb, string checkText, AssessmentResult result)
    {
        AppendCommentedField(sb, "-- Check  : ", checkText);
        AppendCommentedField(sb, "-- Target : ", $"{result.TargetName} ({result.TargetType})");
        AppendCommentedField(sb, "-- Message: ", result.Message);
        if (!string.IsNullOrEmpty(result.Description))
            AppendCommentedField(sb, "-- Detail : ", result.Description);
    }

    /// <summary>
    /// Generate remediation SQL script for all failed assessments. Invariant: every line is a constant, a count, the clock
    /// or goes through <see cref="AppendCommentedField"/>. Census (Roslyn tree):
    /// SqlAssessmentServiceTests.GenerateRemediationScript_EveryLineIsAConstantACountTheClockOrCommented.
    /// </summary>
    public string GenerateRemediationScript(AssessmentSummary summary)
    {
        var sb = new System.Text.StringBuilder();

        sb.AppendLine("-- SQL Vulnerability Assessment - Remediation Script");
        sb.AppendLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"-- Total Checks: {summary.TotalChecks}");
        // R1 (fix round 1): a run with no Pass row prints no Passed count, here too (WORDING W18, APPROVED, decision 2026-10-27-1740 answer 7).
        if (summary.HasPassRate)
            sb.AppendLine($"-- Passed: {summary.PassedChecks}, Failed: {summary.FailedChecks}");
        else
            sb.AppendLine($"-- Failed: {summary.FailedChecks}");
        // L3 (fix round 1): the informational rows are in Total Checks; name them so the header adds up (WORDING W19, APPROVED, decision 2026-10-27-1740 answer 7).
        if (summary.InformationalChecks > 0)
            sb.AppendLine($"-- Informational: {summary.InformationalChecks} (notes from Microsoft, listed but not scored; no fix below)");
        if (summary.NotRunChecks > 0)
            sb.AppendLine($"-- Not run: {summary.NotRunChecks} (the probe failed or could not read; these rules were not evaluated)");
        sb.AppendLine("-- ===============================================");
        sb.AppendLine();

        // L2: the findings, through the one row bucket (an informational row is never a fix). L5 (fix round 1): the
        // section through THE severity band (AssessmentResultClassifier.BandOf, ranked by AssessmentPdf.SevRank), so a
        // Low finding ("Low") joins the "LOW SEVERITY" section, as it did when it read "Information". That section is a
        // finding section with a fix ("SUGGESTED FIXES", decision 2026-10-28-0215 answer 1), never "informational".
        var failedResults = summary.Results.Where(AssessmentResultClassifier.IsFinding).ToList();
        var nonIndexFindings = failedResults.Where(r => !string.Equals(r.CheckId, "MissingIndex", StringComparison.OrdinalIgnoreCase)).ToList();
        var missingIndexResults = failedResults.Where(r => string.Equals(r.CheckId, "MissingIndex", StringComparison.OrdinalIgnoreCase)).ToList();

        var criticalResults = nonIndexFindings.Where(r => AssessmentResultClassifier.BandOf(r.Severity) == AssessmentResultClassifier.SeverityBand.High).ToList();
        var warningResults = nonIndexFindings.Where(r => AssessmentResultClassifier.BandOf(r.Severity) == AssessmentResultClassifier.SeverityBand.Medium).ToList();
        var infoResults = nonIndexFindings.Where(r => AssessmentResultClassifier.BandOf(r.Severity) == AssessmentResultClassifier.SeverityBand.Low).ToList();

        void WriteSection(string header, List<AssessmentResult> items)
        {
            if (!items.Any()) return;
            sb.AppendLine();
            sb.AppendLine($"-- {header}");
            sb.AppendLine("-- ===============================================");
            foreach (var result in items)
            {
                AppendFindingFields(sb, $"{result.CheckId} — {result.DisplayName}", result); // voice-lint:allow this line existed with its em dash and only moved; the output text is unchanged

                // Remediation SQL from the engine is rarely populated — fall back to the
                // advisory Message text, which is always the actionable recommendation.
                var remediationText = !string.IsNullOrWhiteSpace(result.Remediation)
                    ? result.Remediation.Trim()
                    : result.Message.Trim();

                AppendCommentedAction(sb, remediationText);
                if (!string.IsNullOrEmpty(result.HelpLink))
                    AppendCommentedField(sb, "-- Ref    : ", result.HelpLink);

                sb.AppendLine();
            }
        }

        WriteSection("HIGH SEVERITY — REQUIRED FIXES", criticalResults);
        WriteSection("MEDIUM SEVERITY — RECOMMENDED FIXES", warningResults);
        WriteSection("LOW SEVERITY — SUGGESTED FIXES", infoResults); // voice-lint:allow the approved title (decision 2026-10-28-0215 answer 1); the em dash matches its two siblings

        if (missingIndexResults.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("-- MISSING INDEX SUGGESTIONS");
            sb.AppendLine("-- ===============================================");
            sb.AppendLine(IndexDdlGuardrails.FormatHeader(IndexDdlOperation.Create, "each table below"));
            sb.AppendLine("-- Every statement below is commented out. Nothing here runs until you choose to uncomment it.");
            sb.AppendLine();
            foreach (var result in missingIndexResults)
            {
                AppendFindingFields(sb, $"{result.CheckId} - {result.DisplayName}", result);

                var remediationText = !string.IsNullOrWhiteSpace(result.Remediation)
                    ? result.Remediation.Trim()
                    : result.Message.Trim();

                AppendCommentedAction(sb, remediationText);
                if (!string.IsNullOrEmpty(result.HelpLink))
                    AppendCommentedField(sb, "-- Ref    : ", result.HelpLink);

                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Set to true to include the SqlQuery column in CSV exports.
    /// Internal flag — not exposed as a user setting.
    /// </summary>
    private const bool ExportSqlQuery = true;

    /// <summary>
    /// Export results to CSV
    /// </summary>
    // Brief item W9.
    [ReadsAssessmentStatus("serialiser: writes the stored token to the VA CSV")]
    public string ExportToCsv(AssessmentSummary summary)
    {
        var sb = new System.Text.StringBuilder();

        sb.AppendLine(ExportSqlQuery
            ? "CheckId,DisplayName,Message,Severity,RawSeverity,TargetName,TargetType,Category,Description,Remediation,HelpLink,Status,ImplementationType,SqlQuery,ThisServer,ThisDomain,IsSQLAzure,IsSQLMI,UTCDateTime"
            : "CheckId,DisplayName,Message,Severity,RawSeverity,TargetName,TargetType,Category,Description,Remediation,HelpLink,Status,ThisServer,ThisDomain,IsSQLAzure,IsSQLMI,UTCDateTime");

        // the app's own Import, the auto-upload and the SQLDBA chain read this file, so its bytes are dev main's: no
        // formula guard, quotes written here. Census row: PageCsvCellCensusTests.Writers (Machine).
        foreach (var result in summary.Results)
        {
            var row = $"\"{EscapeCsv(result.SafeDisplayId)}\",\"{EscapeCsv(result.DisplayName)}\",\"{EscapeCsv(result.Message)}\",\"{result.Severity}\",\"{result.RawSeverity}\",\"{EscapeCsv(result.TargetName)}\",\"{result.TargetType}\",\"{EscapeCsv(result.Category)}\",\"{EscapeCsv(result.Description)}\",\"{EscapeCsv(result.Remediation)}\",\"{EscapeCsv(result.HelpLink)}\",\"{result.Status}\"";

            if (ExportSqlQuery)
                row += $",\"{result.ImplementationType}\",\"{EscapeCsv(result.SqlQuery)}\"";

            row += $",\"{EscapeCsv(result.ThisServer ?? "")}\",\"{EscapeCsv(result.ThisDomain ?? "")}\",\"{(result.IsSQLAzure.HasValue ? (result.IsSQLAzure.Value ? "1" : "0") : "")}\",\"{(result.IsSQLMI.HasValue ? (result.IsSQLMI.Value ? "1" : "0") : "")}\",\"{EscapeCsv(result.UTCDateTime ?? "")}\"";

            sb.AppendLine(row);
        }

        return sb.ToString();
    }

    private string EscapeCsv(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // Collapse newlines so multi-line values (e.g. SQL queries) don't break single-line CSV rows
        value = value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        return value.Replace("\"", "\"\"");
    }

    /// <summary>
    /// The on/off gate <see cref="RunServerAssessmentAsync"/> calls instead of
    /// <see cref="SaveCsvToOutputFolderAsync"/> directly, so the CLI's opt-out is a real branch a
    /// test can drive (internal, not private — InternalsVisibleTo SQLTriage.Tests) rather than a
    /// claim only readable from source. <paramref name="autoSaveCsv"/> false is a no-op: no
    /// directory is touched, no file is written.
    /// </summary>
    internal async Task MaybeSaveCsvToOutputFolderAsync(AssessmentSummary summary, string serverName, bool autoSaveCsv,
        Action<string, string>? onUploadFailed = null)
    {
        if (autoSaveCsv)
            await SaveCsvToOutputFolderAsync(summary, serverName, onUploadFailed);
    }

    /// <summary>
    /// A failed assessment-CSV upload is visible: one Warning and, when the run's CALLER passed a sink, one toast in THAT
    /// caller's circuit. The reason has already passed SasRedactor (ExportResult.Message's setter, or SasRedactor.Describe).
    /// Census: SqlAssessmentUploadFailureTests.
    ///
    /// <para>INV-T1 (lane toast-broadcast-to-every-circuit, 2026-10-27): this service is a SINGLETON and the run is one
    /// page action, so the result goes back through the per-call <paramref name="onUploadFailed"/> (title, message) the
    /// page passed, never through a ToastService held here (that would be the ROOT scope's, painted nowhere) and never
    /// through ToastBroadcast (that would paint one user's failure in every circuit). ToastRoutingCensusTests.</para>
    /// </summary>
    private void ReportUploadFailure(string fileName, string reason, Action<string, string>? onUploadFailed)
    {
        _logger.LogWarning("Assessment upload failed: {Reason} ({FileName})", reason, fileName);
        onUploadFailed?.Invoke("Assessment upload failed", reason);
    }

    /// <summary>
    /// Automatically save CSV results to output folder when assessment finishes.
    ///
    /// <para><b>Never attests nothing (lane9-05, 2026-08-28).</b> Adrian's 2026-07-16
    /// ruling was only half enforced: the Vulnerability Assessment page refuses to auto-export a run
    /// that measured nothing, and the multi-server runner then called this method unconditionally
    /// anyway. Proved by producing one - a four-target run in which every target failed wrote
    /// <c>VulnerabilityAssessment_MultiServer_4_&lt;stamp&gt;.csv</c>, 202 bytes, a header row and
    /// nothing else, for a run that measured nothing. The refusal lives HERE rather than at that one
    /// call site because the same shape reaches this method from the per-server path too: a server
    /// that connects and returns no rows produced the identical header-only artifact.</para>
    /// </summary>

    private async Task SaveCsvToOutputFolderAsync(AssessmentSummary summary, string serverName, Action<string, string>? onUploadFailed = null)
    {
        if (summary?.Results is null || summary.Results.Count == 0)
        {
            // A header row is not a report. An empty CSV in the output folder is picked up by the
            // page's own Import modal and File Browser, which glob this directory, so it is
            // offerable to a client as an assessment of the servers named in its filename.
            _logger.LogWarning(
                "CSV export skipped for {Server}: the run produced no assessment results, so there "
                + "is nothing to attest.", LogAnon.S(serverName));
            return;
        }

        try
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var outputDir = Path.Combine(baseDir, "output");

            // Ensure the output directory exists
            if (!Directory.Exists(outputDir))
            {
                Directory.CreateDirectory(outputDir);
                // Brief delay to allow filesystem to settle
                await Task.Delay(100);
            }

            // Final verification before writing
            if (!Directory.Exists(outputDir))
            {
                _logger.LogError("Failed to create output directory: {OutputDir}", outputDir);
                return;
            }

            var fileName = $"VulnerabilityAssessment_{SanitizeFileName(serverName)}_{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}.csv";
            var filePath = Path.Combine(outputDir, fileName);

            var csv = ExportToCsv(summary);
            await File.WriteAllTextAsync(filePath, csv);

            _logger.LogInformation("CSV export saved to: {FilePath}", filePath);

            // Auto-upload to Azure if enabled — fire-and-forget, never fails the export
            if (_blobExport is { IsConfigured: true, AutoUploadCsvs: true })
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // The result is read: UploadLocalCsvAsync never throws, so a refused token used to be silent here.
                        var upload = await _blobExport.UploadLocalCsvAsync(filePath, serverName);
                        if (!upload.Success) ReportUploadFailure(fileName, upload.Message, onUploadFailed);
                    }
                    catch (Exception uploadEx)
                    {
                        ReportUploadFailure(fileName, SafeErrorText.ForSharedStore(uploadEx, _logger), onUploadFailed);
                    }
                });
            }
            else
            {
                _blobExport?.NoteSkippedUpload();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to auto-export CSV to output folder");
        }
    }

    /// <summary>
    /// Sanitize a string for use as a file name by removing invalid characters
    /// </summary>
    private static string SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return "unknown";

        // Characters invalid in Windows file names: < > : " / \ | ? *
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(fileName.Where(c => !invalidChars.Contains(c)).ToArray());

        // Replace multiple spaces/underscores with single underscore
        sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"[\s_]+", "_");

        return string.IsNullOrWhiteSpace(sanitized) ? "unknown" : sanitized;
    }

    // ── Multi-server orchestration ────────────────────────────────────────────

    /// <summary>
    /// Runs assessment across multiple (connection, serverName) pairs in parallel batches,
    /// then merges the results into a single deduplicated catch-all summary.
    /// Checks that fire on multiple servers/databases are collapsed into one row;
    /// the TargetName accumulates all affected instances.
    ///   e.g. Server[@Name='MSI; PROD']/Database[@Name='DB1; DB2']
    /// One consolidated CSV is written to .\output\ when all servers finish.
    ///
    /// <para><b>Returns a <see cref="MultiServerAssessmentRun"/>, not a bare summary
    /// (pages-r2-02).</b> A per-server failure is caught here so one bad target cannot fault the
    /// whole run, and until 2026-08-28 the only trace of it was a log line: the caller got the
    /// merge and had no way to tell which of its targets were in it. The Vulnerability Assessment
    /// page therefore named every TARGET on the client PDF cover beside a pass rate measured on
    /// the ones that answered. The outcome per target is now recorded where it happens and
    /// travels back with the merge. See the run type's own doc for why the reporting set cannot
    /// be recovered from the merged rows.</para>
    /// </summary>
    public async Task<MultiServerAssessmentRun> RunMultiServerAssessmentAsync(
        IReadOnlyList<(string ConnectionString, string ServerName)> targets,
        int parallelism = 3,
        IProgress<ServerAssessmentProgress>? progress = null,
        CancellationToken ct = default,
        Action<string, string>? onUploadFailed = null)
    {
        var allSummaries = new List<AssessmentSummary>(targets.Count);
        // Keyed by target index, not by name: two connections may legitimately name the same
        // instance, and a dictionary keyed by name would silently merge their outcomes.
        var outcomes = new ServerAssessmentOutcome?[targets.Count];
        var semaphore = new SemaphoreSlim(parallelism);
        var lockObj = new object();
        int completed = 0;

        var tasks = targets.Select(async (target, index) =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                // The Microsoft SQL Assessment Engine (SMO GetAssessmentResults) is a
                // synchronous, non-cancellable call — we can stop launching new servers
                // but not abort one already in flight. Skip any server not yet started.
                if (ct.IsCancellationRequested)
                {
                    outcomes[index] = new ServerAssessmentOutcome(
                        target.ServerName, 0, "the run was stopped before this server was attempted");
                    progress?.Report(new ServerAssessmentProgress(
                        completed, targets.Count, target.ServerName, ServerAssessmentPhase.Cancelled));
                    return;
                }
                progress?.Report(new ServerAssessmentProgress(
                    completed, targets.Count, target.ServerName, ServerAssessmentPhase.Starting));
                var summary = await RunServerAssessmentAsync(target.ConnectionString, target.ServerName, ct, onUploadFailed: onUploadFailed);
                int done;
                lock (lockObj)
                {
                    allSummaries.Add(summary);
                    done = ++completed;
                }
                // Rows, not "it returned": a server that answers with nothing has measured
                // nothing, and a report that names it is asserting coverage it does not have.
                outcomes[index] = new ServerAssessmentOutcome(
                    target.ServerName,
                    summary.Results.Count,
                    summary.Results.Count > 0 ? null : summary.NotRunReason ?? "the assessment returned no results for this server");
                progress?.Report(new ServerAssessmentProgress(
                    Completed: done, Total: targets.Count, ServerName: target.ServerName,
                    ServerAssessmentPhase.Completed, RowCount: summary.Results.Count));
            }
            catch (Exception cex) when (cex is OperationCanceledException || CancellationClassifier.IsCancelled(cex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, cex);
                // Cancelled before/at start - drop this server, but say so rather than letting it
                // vanish into a coverage figure that reads as if it had been assessed.
                outcomes[index] = new ServerAssessmentOutcome(
                    target.ServerName, 0, "the run was stopped before this server produced results");
                progress?.Report(new ServerAssessmentProgress(
                    completed, targets.Count, target.ServerName, ServerAssessmentPhase.Cancelled));
            }
            catch (Exception ex)
            {
                // One unreachable/failed server must not fault the whole multi-server run
                // (Task.WhenAll would surface the first exception and abandon the rest).
                // Log it, record WHY it produced nothing, advance progress, carry on.
                _logger.LogError(ex, "Assessment failed for {Server}; skipping and continuing", LogAnon.S(target.ServerName));
                int done;
                lock (lockObj) { done = ++completed; }
                var failText = SafeErrorText.ForSharedStore(ex, _logger);
                outcomes[index] = new ServerAssessmentOutcome(target.ServerName, 0, failText);
                progress?.Report(new ServerAssessmentProgress(
                    Completed: done, Total: targets.Count, ServerName: target.ServerName,
                    ServerAssessmentPhase.Failed, Error: failText));
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        var merged = MergeResults(allSummaries);

        // Save one consolidated CSV for the whole run
        var serverLabel = targets.Count == 1
            ? SanitizeFileName(targets[0].ServerName)
            : $"MultiServer_{targets.Count}";
        await SaveCsvToOutputFolderAsync(merged, serverLabel, onUploadFailed);

        return new MultiServerAssessmentRun
        {
            Summary = merged,
            PlannedServers = targets.Select(t => t.ServerName).ToList(),
            // A slot is only null if a task neither ran nor threw, which Task.WhenAll above rules
            // out; the coalesce is here so an unforeseen path degrades to "produced nothing, reason
            // unknown" rather than to a silently shorter coverage list.
            Outcomes = outcomes
                .Select((o, i) => o ?? new ServerAssessmentOutcome(targets[i].ServerName, 0, null))
                .ToList(),
        };
    }

    /// <summary>
    /// Deduplicates results from multiple per-server summaries into a single catch-all summary.
    ///
    /// Merge key: (CheckId, Message) — Message discriminates checks that fire once per object
    /// (e.g. BackupTables fires a separate row per backup table, each with a distinct Message).
    ///
    /// For rows with the same key:
    ///   • Server-level checks: Server[@Name='MSI; PROD']
    ///   • Database-level checks: Server[@Name='MSI; PROD']/Database[@Name='DB1; DB2']
    ///     — when the same database name appears on two different servers it is listed once per
    ///       server segment so the reader can tell which server owns which database.
    /// </summary>
    public static AssessmentSummary MergeResults(IEnumerable<AssessmentSummary> summaries)
    {
        // (CheckId, Message) → accumulated parsed target state
        // Tuple comparer: case-insensitive on both elements
        var tupleComparer = new TupleOrdinalIgnoreCaseComparer();
        var mergeMap = new Dictionary<(string, string), MergeEntry>(tupleComparer);

        foreach (var summary in summaries)
        {
            foreach (var r in summary.Results)
            {
                var key = (r.CheckId, r.Message);

                if (!mergeMap.TryGetValue(key, out var entry))
                {
                    entry = new MergeEntry(r);
                    mergeMap[key] = entry;
                }
                else
                {
                    entry.Merge(r.TargetName);
                }
            }
        }

        // I2: the merged counts are derived from the merged rows. Before this lane every non-Passed row, a not-run one
        // included, was counted as Failed here.
        return AssessmentSummary.FromResults(mergeMap.Values.Select(entry => entry.ToResult()).ToList());
    }

    // ── TargetName XPath-style accumulator ───────────────────────────────────

    /// <summary>
    /// Parses and accumulates XPath-style SQL Assessment target paths.
    ///
    /// Supported forms:
    ///   Server[@Name='MSI']
    ///   Server[@Name='MSI']/Database[@Name='Sales_PowerBI']
    ///
    /// When the same check fires for multiple servers/databases the names are
    /// appended within the existing @Name attribute, separated by "; ".
    /// The final rendered form is always valid enough for display purposes:
    ///   Server[@Name='MSI; PROD']/Database[@Name='DB1; DB2']
    ///
    /// Database names are tracked per-server so the mapping is never ambiguous.
    /// </summary>
    private sealed class MergeEntry
    {
        private readonly AssessmentResult _prototype;

        // Ordered list of server names seen (preserves first-seen order)
        private readonly List<string> _servers = new();

        // Per-server: ordered list of database names seen on that server (or empty = server-level check)
        private readonly Dictionary<string, List<string>> _serverDbs =
            new(StringComparer.OrdinalIgnoreCase);

        internal MergeEntry(AssessmentResult prototype)
        {
            _prototype = prototype;
            ParseAndAccumulate(prototype.TargetName);
        }

        internal void Merge(string targetName) => ParseAndAccumulate(targetName);

        private void ParseAndAccumulate(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
                return;

            ParseTarget(targetName, out var serverName, out var dbName);

            if (serverName == null)
                return;

            if (!_serverDbs.TryGetValue(serverName, out var dbs))
            {
                _servers.Add(serverName);
                dbs = new List<string>();
                _serverDbs[serverName] = dbs;
            }

            if (dbName != null && !dbs.Contains(dbName, StringComparer.OrdinalIgnoreCase))
                dbs.Add(dbName);
        }

        [ReadsAssessmentStatus("copy: the multi-server merge copies its prototype's token")]
        internal AssessmentResult ToResult()
        {
            var r = new AssessmentResult
            {
                CheckId = _prototype.CheckId,
                DisplayId = _prototype.DisplayId,
                DisplayName = _prototype.DisplayName,
                Message = _prototype.Message,
                Severity = _prototype.Severity,
                RawSeverity = _prototype.RawSeverity,
                TargetType = _prototype.TargetType,
                Category = _prototype.Category,
                Description = _prototype.Description,
                Eli5Description = _prototype.Eli5Description,
                HelpLink = _prototype.HelpLink,
                Remediation = _prototype.Remediation,
                Eli5Remediation = _prototype.Eli5Remediation,
                Status = _prototype.Status,
                TargetName = BuildTargetName(),
                ImplementationType = _prototype.ImplementationType,
                SqlQuery = _prototype.SqlQuery,
                // ThisServer is intentionally null for multi-server merged results
                ThisDomain = _prototype.ThisDomain,
                IsSQLAzure = _prototype.IsSQLAzure,
                IsSQLMI = _prototype.IsSQLMI,
                UTCDateTime = _prototype.UTCDateTime,
            };
            return r;
        }

        private string BuildTargetName()
        {
            // All servers share the same set of database names → collapsed target
            //   Server[@Name='MSI; PROD']/Database[@Name='DB1; DB2']
            // If databases differ per server, build one segment per server:
            //   Server[@Name='MSI']/Database[@Name='DB1']; Server[@Name='PROD']/Database[@Name='DB2']

            // Check if all servers have identical database lists (or all server-level)
            var allDbs = _serverDbs.Values.Select(d => string.Join("|", d)).Distinct().ToList();

            if (allDbs.Count <= 1)
            {
                // Uniform: collapse into a single XPath expression
                var serverPart = $"Server[@Name='{string.Join("; ", _servers)}']";
                var dbs = _serverDbs.Values.FirstOrDefault(d => d.Count > 0);
                return dbs != null && dbs.Count > 0
                    ? $"{serverPart}/Database[@Name='{string.Join("; ", dbs)}']"
                    : serverPart;
            }
            else
            {
                // Non-uniform: one segment per server
                var segments = _servers.Select(srv =>
                {
                    var dbs = _serverDbs[srv];
                    return dbs.Count > 0
                        ? $"Server[@Name='{srv}']/Database[@Name='{string.Join("; ", dbs)}']"
                        : $"Server[@Name='{srv}']";
                });
                return string.Join("; ", segments);
            }
        }

        /// <summary>
        /// Extracts server name and optional database name from an XPath-style target path.
        ///   "Server[@Name='MSI']"                           → ("MSI", null)
        ///   "Server[@Name='MSI']/Database[@Name='MyDB']"    → ("MSI", "MyDB")
        /// </summary>
        private static void ParseTarget(string target, out string? serverName, out string? dbName)
        {
            serverName = null;
            dbName = null;

            // Extract Server name
            var sStart = target.IndexOf("Server[@Name='", StringComparison.Ordinal);
            if (sStart < 0) return;
            sStart += "Server[@Name='".Length;
            var sEnd = target.IndexOf("'", sStart, StringComparison.Ordinal);
            if (sEnd < 0) return;
            serverName = target[sStart..sEnd];

            // Extract Database name if present
            var dStart = target.IndexOf("/Database[@Name='", sEnd, StringComparison.Ordinal);
            if (dStart < 0) return;
            dStart += "/Database[@Name='".Length;
            var dEnd = target.IndexOf("'", dStart, StringComparison.Ordinal);
            if (dEnd < 0) return;
            dbName = target[dStart..dEnd];
        }
    }
}

// Tuple equality comparer used by MergeResults
file sealed class TupleOrdinalIgnoreCaseComparer : IEqualityComparer<(string, string)>
{
    public bool Equals((string, string) x, (string, string) y) =>
        string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string, string) obj) =>
        HashCode.Combine(
            obj.Item1?.ToUpperInvariant() ?? "",
            obj.Item2?.ToUpperInvariant() ?? "");
}

// Model classes
internal class AssessmentCheckDefinition
{
    public string CheckId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Eli5Description { get; set; } = "";
    public string BusinessImpact { get; set; } = "";
    public string Category { get; set; } = "";
    public string Severity { get; set; } = "";
    public string HelpLink { get; set; } = "";
    public string Remediation { get; set; } = "";
    public string Eli5Remediation { get; set; } = "";
    public string Sql { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string ImplementationType { get; set; } = "Sql"; // Sql, or Info (a ruleset rule with no query/sql probe)
}

public class AssessmentResult
{
    public string CheckId { get; set; } = "";
    public string DisplayId { get; set; } = "";
    public string SafeDisplayId => !string.IsNullOrWhiteSpace(DisplayId) ? DisplayId : CheckId;
    public string DisplayName { get; set; } = "";
    public string Message { get; set; } = "";
    public string Severity { get; set; } = "";
    public string TargetName { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string Eli5Description { get; set; } = "";
    public string BusinessImpact { get; set; } = "";
    public string HelpLink { get; set; } = "";
    public string Remediation { get; set; } = "";
    public string Eli5Remediation { get; set; } = "";
    public string Status { get; set; } = "";
    public string RawSeverity { get; set; } = "";
    public string SqlQuery { get; set; } = "";
    public string ImplementationType { get; set; } = "";
    /// <summary>Provenance of this finding for report bundles. "Microsoft VA" for the MS Vulnerability Assessment scan; "Corpus" for SQLTriage corpus check results.</summary>
    public string Source { get; set; } = "Microsoft VA";
    /// <summary>I-3: a corpus row's offending objects (CheckResult.Offenders), copied by ReportBundleService.CorpusToAssessment
    /// (ReportBundleMeasuredMessageTests); null for a Microsoft VA row.</summary>
    public System.Collections.Generic.IReadOnlyList<SQLTriage.Data.Findings.FindingObject>? Offenders { get; set; }
    /// <summary>I-3: the true offender count (CheckResult.OffendersTotal); null when absent.</summary>
    public int? OffendersTotal { get; set; }
    /// <summary>I-4: some offender rows could not be read (CheckResult.OffendersUnreadable non-empty), copied by
    /// ReportBundleService.CorpusToAssessment; the reason lines themselves never reach a deliverable.</summary>
    public bool OffendersIncomplete { get; set; }
    // Server identity — populated per-server; NULL in consolidated multi-server exports
    public string? ThisServer { get; set; }
    public string? ThisDomain { get; set; }
    public bool? IsSQLAzure { get; set; }
    public bool? IsSQLMI { get; set; }
    public string? UTCDateTime { get; set; }
}

public class AssessmentSummary
{
    /// <summary>Set when the run gate refused this server (INV-U5a-5): nothing ran.</summary>
    public string? NotRunReason { get; set; }
    public List<AssessmentResult> Results { get; set; } = new();
    public int TotalChecks { get; set; }
    public int PassedChecks { get; set; }
    public int FailedChecks { get; set; }
    /// <summary>Rows whose rule was not evaluated (Status Unassessed): in the total, never in passed or failed.</summary>
    public int NotRunChecks { get; set; }
    /// <summary>Rows whose rule fired at Information (Status Info, L3): listed, in the total, never in passed, never in
    /// failed, never in a pass-rate denominator. Total = Passed + Failed + Informational + NotRun.</summary>
    public int InformationalChecks { get; set; }

    /// <summary>
    /// R1 (Adrian 2026-10-27 09:54, "Hide rate when no passes"): THE one decision whether a pass rate and a Passed count
    /// are shown. The engine reports only the rules that fired, so after the low/info scoring change a live run has no
    /// Pass row; with no Pass row the VA page, its print cover, the Findings PDF and the Executive Briefing show the
    /// findings, informational and not-run counts and AssessmentResultClassifier.NoPassRateLine, never "0%".
    /// </summary>
    public bool HasPassRate => PassedChecks > 0;

    /// <summary>
    /// Pass rate over the rules that were SCORED: Pass / (Pass + Findings). Not-run rows are out of the denominator (a
    /// rule the engine could not read is a permissions gap, not a compliance failure: ComplianceScoreService ruling #4)
    /// and so are informational rows (L3). Null when <see cref="HasPassRate"/> is false (R1): an empty or pass-less
    /// denominator is "no rate", never 0%. The VA print cover reads it. Pinned by AssessmentResultClassifierTests.
    /// </summary>
    public double? ScoredPassRate => HasPassRate
        ? (double)PassedChecks / (PassedChecks + FailedChecks) * 100 : null;

    /// <summary>
    /// INVARIANT I2 (lane bundle-assessment-probe-honesty, 2026-10-26): <b>every count is derived from rows.</b> THE one
    /// place an Assessment summary's counts are computed: RunServerAssessmentAsync's end of run, MergeResults, and the
    /// VA page's three recounts (scope filter, single-file import, multi-file import) all call it, so no tally can
    /// exist that is not a row. Each row's bucket is <see cref="AssessmentResultClassifier.BucketOf"/> (L2, lane
    /// assessment-low-info-recommendations-score-passed, 2026-10-27): NotRun, Pass, Info, and Finding = every other
    /// row (a legacy imported "Error" or "Skipped" row stays in Failed, as the scope-filter recount counted it
    /// before). So Total = Passed + Failed + Informational + NotRun. Pinned by AssessmentResultClassifierTests and
    /// AssessmentLowInfoScoringTests.
    /// </summary>
    public static AssessmentSummary FromResults(List<AssessmentResult> rows, string? notRunReason = null)
    {
        int pass = 0, notRun = 0, info = 0;
        foreach (var r in rows)
        {
            switch (AssessmentResultClassifier.BucketOf(r))
            {
                case AssessmentBucket.Pass: pass++; break;
                case AssessmentBucket.NotRun: notRun++; break;
                case AssessmentBucket.Info: info++; break;
            }
        }
        return new AssessmentSummary
        {
            NotRunReason = notRunReason,
            Results = rows,
            TotalChecks = rows.Count,
            PassedChecks = pass,
            NotRunChecks = notRun,
            InformationalChecks = info,
            FailedChecks = rows.Count - pass - notRun - info,
        };
    }
}

// Holds an executable implementation extracted from a probe entry
internal class ImplementationDefinition
{
    public string? Sql { get; set; }
    public string? Query { get; set; }
}
