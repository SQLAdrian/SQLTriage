/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Persists governance and compliance scores to SQLite for historical trending.
    /// Each snapshot is checksummed with HMAC-SHA256; a separate integrity table
    /// stores the chain so tampering is detectable.
    /// </summary>
    public class GovernanceHistoryService : IDisposable
    {
        private readonly ILogger<GovernanceHistoryService> _logger;
        private readonly string _connectionString;
        private readonly byte[] _hmacKey;
        private readonly System.Timers.Timer _purgeTimer;
        private readonly int _retentionDays;
        private readonly object _writeLock = new();

        /// <summary>
        /// The integrity chain's state after the last <see cref="VerifyIntegrityChain"/>: true = a violation was found,
        /// false = every surviving record verified, NULL = the verification could not complete (or has not run), which is
        /// neither a tamper finding nor an intact chain (lane bundle-governance-history-honesty, M1; GovernanceIntegrityChainTests).
        /// </summary>
        public bool? IntegrityBroken { get; private set; }

        /// <summary>
        /// True when the oldest surviving integrity record links to a predecessor that is no longer stored (earlier records
        /// were purged), so the chain's head could not be verified; the records after it are still verified normally.
        /// </summary>
        public bool IntegrityHeadUnverifiable { get; private set; }

        /// <summary>Test seam (lane wait-history-five-minute-sums, S29): the free-disk probe of <see cref="PurgeOldRecords"/>'s
        /// guarded page return; null is <see cref="SqliteCipherHelper.FreeDiskBytes"/>.</summary>
        internal Func<string, long>? FreeDiskProbe { get; set; }

        public GovernanceHistoryService(ILogger<GovernanceHistoryService> logger, int retentionDays = 365, string? dbDir = null)
        {
            _logger = logger;
            _retentionDays = retentionDays;
            var resolvedDir = dbDir ?? AppDomain.CurrentDomain.BaseDirectory;
            var dbPath = Path.Combine(resolvedDir, "governance-history.db");
            _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";

            // Load or generate HMAC key
            var keyPath = Path.Combine(resolvedDir, ".governance-hmac-key");
            if (File.Exists(keyPath))
            {
                _hmacKey = File.ReadAllBytes(keyPath);
            }
            else
            {
                _hmacKey = RandomNumberGenerator.GetBytes(32);
                File.WriteAllBytes(keyPath, _hmacKey);
            }

            InitializeSchema();
            VerifyIntegrityChain();
            // DE-C2: purge legacy rows whose recorded_at has a '+00:00' suffix.
            // These rows were written by earlier builds using DateTime.UtcNow.ToString("o").
            // They silently never matched the SQLite datetime() purge because of the suffix.
            PurgeLegacyOffsetRows();

            _purgeTimer = new System.Timers.Timer(TimeSpan.FromHours(24).TotalMilliseconds);
            _purgeTimer.Elapsed += (_, _) => PurgeOldRecords();
            _purgeTimer.Start();
        }

        private void InitializeSchema()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA foreign_keys=ON;
                    -- DE-C3: MUST be set before any tables are created (no-op on existing DBs with auto_vacuum=NONE;
                    -- those will get auto_vacuum on the next fresh install or SQLCipher migration).
                    PRAGMA auto_vacuum=INCREMENTAL;

                    CREATE TABLE IF NOT EXISTS governance_history (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        server_name     TEXT NOT NULL,
                        recorded_at     TEXT NOT NULL DEFAULT (datetime('now')),
                        overall_score   REAL NOT NULL,
                        band            TEXT NOT NULL,
                        security_score  REAL,
                        performance_score REAL,
                        reliability_score REAL,
                        compliance_score  REAL,
                        cost_score      REAL,
                        total_findings  INTEGER,
                        passed_findings INTEGER,
                        failed_findings INTEGER,
                        is_indicative   INTEGER DEFAULT 1
                    );

                    CREATE INDEX IF NOT EXISTS idx_gov_hist_server_time
                        ON governance_history(server_name, recorded_at);

                    CREATE TABLE IF NOT EXISTS compliance_history (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        server_name     TEXT NOT NULL,
                        recorded_at     TEXT NOT NULL DEFAULT (datetime('now')),
                        framework       TEXT NOT NULL,
                        control_id      TEXT NOT NULL,
                        control_name    TEXT NOT NULL,
                        checks_total    INTEGER,
                        checks_passed   INTEGER,
                        coverage_pct    REAL
                    );

                    CREATE INDEX IF NOT EXISTS idx_comp_hist_server_fw_time
                        ON compliance_history(server_name, framework, recorded_at);

                    CREATE TABLE IF NOT EXISTS check_results (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        server_name     TEXT NOT NULL,
                        recorded_at     TEXT NOT NULL DEFAULT (datetime('now')),
                        check_id        TEXT NOT NULL,
                        check_name      TEXT NOT NULL,
                        category        TEXT NOT NULL,
                        severity        TEXT NOT NULL,
                        passed          INTEGER NOT NULL,
                        actual_value    REAL,
                        expected_value  INTEGER,
                        message         TEXT,
                        duration_ms     INTEGER,
                        -- Ruling #4 (2026-07-20). The raw verdict tier, because `passed` alone
                        -- CANNOT represent one: PASS/SKIP/INFO/WARN all persist as passed=1, so a
                        -- WARN rehydrated after a restart came back indistinguishable from a
                        -- genuine PASS — Verdict null, IsWarn false, IsScorable TRUE — and every
                        -- surface reading rehydrated history (the audit grid, the per-check trend
                        -- pass-rate) rendered a check that could not see the server as a green
                        -- pass. The distinction had to survive the round-trip, not just the run.
                        -- NULL for rows written before this column existed: forward-only, no
                        -- backfill is possible (the information was never recorded).
                        verdict         TEXT,
                        -- small-followups-0924 (item 8, SMALL-D8 = A): the run's CheckResult.ErrorMessage,
                        -- so a run that ERRORED rehydrates unscorable, as the live grid shows it, and not
                        -- as a FAIL. NULL IS NOT AN ERROR: NULL means the run did not error, or the row was
                        -- written before this column existed (forward-only, like verdict: an old run's
                        -- error was never recorded). A non-null value, "" included, IS an error, because
                        -- CheckClassification.IsSkip reads any non-null ErrorMessage as one.
                        error_message   TEXT
                    );

                    CREATE INDEX IF NOT EXISTS idx_check_results_server_time
                        ON check_results(server_name, recorded_at);

                    CREATE INDEX IF NOT EXISTS idx_check_results_server_id
                        ON check_results(server_name, check_id);

                    CREATE TABLE IF NOT EXISTS report_integrity (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        report_type     TEXT NOT NULL,
                        report_id       INTEGER NOT NULL,
                        recorded_at     TEXT NOT NULL DEFAULT (datetime('now')),
                        payload_hash    TEXT NOT NULL,
                        previous_hash   TEXT,
                        chain_hash      TEXT NOT NULL,
                        server_name     TEXT
                    );

                    CREATE INDEX IF NOT EXISTS idx_integrity_type_id
                        ON report_integrity(report_type, report_id);

                    -- Health Score & Risk Rating v1 (Strategic #7)
                    CREATE TABLE IF NOT EXISTS health_score_history (
                        id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                        server_name         TEXT NOT NULL,
                        recorded_date       TEXT NOT NULL,           -- YYYY-MM-DD UTC date key
                        composite_score     INTEGER NOT NULL,
                        perf_score          INTEGER,
                        compliance_score    INTEGER,
                        security_score      INTEGER,
                        resource_score      INTEGER,
                        blocking_score      INTEGER
                    );

                    CREATE UNIQUE INDEX IF NOT EXISTS idx_health_score_server_date
                        ON health_score_history(server_name, recorded_date);

                    -- P3: frozen first-assessment baseline (the ""gospel""). One ACTIVE
                    -- baseline per server; re-baselining marks the old one superseded and
                    -- inserts a new active row. Transitions are computed baseline-vs-latest.
                    CREATE TABLE IF NOT EXISTS baselines (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        server_name     TEXT NOT NULL,
                        captured_at     TEXT NOT NULL DEFAULT (datetime('now')),
                        reason          TEXT,                 -- why re-baselined (milestone note); NULL for the first
                        composite_score INTEGER NOT NULL,     -- health score frozen at baseline time
                        total_checks    INTEGER NOT NULL,
                        passed_checks   INTEGER NOT NULL,
                        failed_checks   INTEGER NOT NULL,
                        is_active       INTEGER NOT NULL DEFAULT 1
                    );

                    CREATE INDEX IF NOT EXISTS idx_baselines_server_active
                        ON baselines(server_name, is_active);

                    -- The per-check pass/fail snapshot frozen with a baseline. Keyed by
                    -- baseline so re-baselining never mutates prior frozen sets.
                    CREATE TABLE IF NOT EXISTS baseline_check_results (
                        baseline_id     INTEGER NOT NULL,
                        check_id        TEXT NOT NULL,
                        check_name      TEXT NOT NULL,
                        category        TEXT NOT NULL,
                        severity        TEXT NOT NULL,
                        passed          INTEGER NOT NULL,
                        effort_hours    REAL NOT NULL DEFAULT 0,
                        verdict         TEXT,                 -- B1: raw verdict tier frozen with the
                                                              -- baseline; NULL on pre-B1 baselines.
                        PRIMARY KEY (baseline_id, check_id),
                        FOREIGN KEY (baseline_id) REFERENCES baselines(id) ON DELETE CASCADE
                    );
                ";
                cmd.ExecuteNonQuery();
                MigrateCheckResultVerdictColumn(conn);
                MigrateCheckResultErrorMessageColumn(conn);
                MigrateBaselineCheckVerdictColumn(conn);
                MigrateCannotSeeColumns(conn);
                MigrateCheckResultOffendersColumn(conn);
                _logger.LogInformation("Governance history database initialized");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize governance history database");
            }
        }

        /// <summary>
        /// small-followups-0924 (item 8, SMALL-D8 = A): add check_results.error_message to databases created
        /// before the column existed, the way <see cref="MigrateCheckResultVerdictColumn"/> adds verdict.
        /// Idempotent (duplicate-column is swallowed) and best-effort. Old rows stay NULL, and NULL IS NOT AN
        /// ERROR: an old run that errored keeps reading as it did (its error was never stored).
        /// </summary>
        private void MigrateCheckResultErrorMessageColumn(SqliteConnection conn)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE check_results ADD COLUMN error_message TEXT";
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (
                ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                // Already migrated — expected on every run after the first.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "check_results.error_message migration failed; check results cannot be recorded or read until the column exists");
            }
        }

        /// <summary>
        /// Lane framework-m5 (field plan O3b): add cannot_see and cannot_see_reason (TEXT NULL) to check_results and
        /// baseline_check_results, with the same ALTER TABLE ADD COLUMN pattern as verdict and error_message. Idempotent
        /// (duplicate-column is swallowed) and best-effort. Old rows stay NULL and render exactly as before (no back-fill);
        /// an OLD build reading new rows ignores the columns and sees the legacy Verdict token (SKIP / WARN).
        /// </summary>
        private void MigrateCannotSeeColumns(SqliteConnection conn)
        {
            foreach (var table in new[] { "check_results", "baseline_check_results" })
            foreach (var column in new[] { "cannot_see", "cannot_see_reason" })
            {
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"ALTER TABLE {IndexDdl.QuoteName(table)} ADD COLUMN {IndexDdl.QuoteName(column)} TEXT";
                    cmd.ExecuteNonQuery();
                }
                catch (SqliteException ex) when (
                    ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                {
                    // Already migrated — expected on every run after the first.
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "{Table}.{Column} migration failed; cannot-see results read as their legacy SKIP/WARN token", table, column);
                }
            }
        }

        /// <summary>
        /// Lane bundle-governance-history-honesty (M3): add check_results.offenders_json (TEXT NULL), the object rows a result
        /// carried when it ran, with the same ALTER TABLE ADD COLUMN pattern as error_message. Idempotent (duplicate-column is
        /// swallowed) and best-effort. Old rows stay NULL and read back with no offenders, exactly as before.
        /// </summary>
        private void MigrateCheckResultOffendersColumn(SqliteConnection conn)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE check_results ADD COLUMN offenders_json TEXT";
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (
                ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                // Already migrated — expected on every run after the first.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "check_results.offenders_json migration failed; check results cannot be recorded or read until the column exists");
            }
        }

        /// <summary>M3: the stored shape of a result's object rows: { "rows": [...], "total": n|null, "unreadable": [...]|null }.</summary>
        private sealed record StoredOffenders(
            [property: System.Text.Json.Serialization.JsonPropertyName("rows")] IReadOnlyList<Data.Findings.FindingObject>? Rows,
            [property: System.Text.Json.Serialization.JsonPropertyName("total")] int? Total,
            [property: System.Text.Json.Serialization.JsonPropertyName("unreadable")] IReadOnlyList<string>? Unreadable);

        /// <summary>M3: the offenders_json value for a result; NULL when it carries none of the three offender properties.</summary>
        private static object OffendersJsonFor(CheckResult result) =>
            result.Offenders is null && result.OffendersTotal is null && result.OffendersUnreadable is null
                ? DBNull.Value
                : JsonSerializer.Serialize(new StoredOffenders(result.Offenders, result.OffendersTotal, result.OffendersUnreadable));

        /// <summary>
        /// M3: the ONE place a history rehydration fills <see cref="CheckResult.Offenders"/>, <see cref="CheckResult.OffendersTotal"/>
        /// and <see cref="CheckResult.OffendersUnreadable"/> from offenders_json, and it sets nothing else (the outcome stays in
        /// the two readers, allow-listed in CheckOutcomeWriteCensusTests). Fail-open per row: a stored row that the
        /// FindingObject constructor refuses goes to OffendersUnreadable while the good rows survive, and a blob that is not
        /// readable at all gives one OffendersUnreadable line and no rows. It never throws the load.
        /// Guard: GovernanceHistoryRoundTripTests.
        /// </summary>
        private static void ApplyStoredOffenders(CheckResult result, string? json)
        {
            if (string.IsNullOrEmpty(json)) return;
            List<Data.Findings.FindingObject>? rows = null;
            int? total = null;
            var unreadable = new List<string>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("unreadable", out var unEl) && unEl.ValueKind == JsonValueKind.Array)
                    foreach (var u in unEl.EnumerateArray())
                        if (u.ValueKind == JsonValueKind.String) unreadable.Add(u.GetString()!);
                if (root.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number && totalEl.TryGetInt32(out var t))
                    total = t;
                if (root.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
                {
                    rows = new List<Data.Findings.FindingObject>();
                    var n = 0;
                    foreach (var el in rowsEl.EnumerateArray())
                    {
                        n++;
                        try
                        {
                            rows.Add(el.Deserialize<Data.Findings.FindingObject>() ?? throw new JsonException("the row is null"));
                        }
                        catch (Exception ex)
                        {
                            unreadable.Add($"history row {n} unreadable: {SafeErrorText.ForResult(ex, null)}"); // INV-RA P1: CheckResult.OffendersUnreadable -> CLI JSON, PDF
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                rows = null;
                total = null;
                unreadable.Clear();
                unreadable.Add($"history offenders unreadable: {SafeErrorText.ForResult(ex, null)}"); // INV-RA P1, as above
            }
            result.Offenders = rows;
            result.OffendersTotal = total;
            result.OffendersUnreadable = unreadable.Count > 0 ? unreadable : null;
        }

        /// <summary>framework-m5: reads a persisted cannot_see value. NULL, or a name this build does not know, is null
        /// (the row then renders from its legacy Verdict token exactly as before).</summary>
        private static CannotSeeState? ReadCannotSee(SqliteDataReader reader, int ordinal) =>
            !reader.IsDBNull(ordinal) && Enum.TryParse<CannotSeeState>(reader.GetString(ordinal), ignoreCase: false, out var s)
                && Enum.IsDefined(s) ? s : null;

        private static string? ReadNullableText(SqliteDataReader reader, int ordinal) =>
            reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

        /// <summary>
        /// Reads check_results.error_message. NULL IS NOT AN ERROR, so NULL stays null: never "" (the
        /// neighbouring message reads map NULL to "", and CheckClassification.IsSkip treats ANY non-null
        /// ErrorMessage, "" included, as an error). The one read all three readers use
        /// (LoadLatestCheckResults, LoadLastKnownResults, GetCheckHistory). Pinned by CheckResultErrorRoundTripTests.
        /// </summary>
        private static string? ReadErrorMessage(SqliteDataReader reader, int ordinal) =>
            reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

        /// <summary>
        /// Ruling #4 (2026-07-20): add check_results.verdict to databases created before the column
        /// existed. CREATE TABLE IF NOT EXISTS above is a no-op on an existing table, so without
        /// this every upgraded install keeps writing WARN as an indistinguishable passed=1 row.
        /// Idempotent (duplicate-column is swallowed) and best-effort: a failed migration must
        /// leave history readable, not take the app down. Follows AlertHistoryService's pattern.
        /// </summary>
        private void MigrateCheckResultVerdictColumn(SqliteConnection conn)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE check_results ADD COLUMN verdict TEXT";
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (
                ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                // Already migrated — expected on every run after the first.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "check_results.verdict migration failed; WARN will not survive a restart");
            }
        }

        /// <summary>
        /// B1 (2026-07-20): add baseline_check_results.verdict to databases whose baselines were
        /// frozen before the column existed. Without the frozen verdict the baseline side is a
        /// bare pass/fail bit, and a WARN frozen INTO a baseline writes passed=1 — so it reads
        /// "was passing" and a later genuine FAIL renders as a pass→fail REGRESSION that never
        /// happened (we never observed it passing).
        ///
        /// Rows left NULL by this migration are handled as UNKNOWN, not back-filled: see
        /// <see cref="BaselineCheckState.HasAssertion"/>.
        /// </summary>
        private void MigrateBaselineCheckVerdictColumn(SqliteConnection conn)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE baseline_check_results ADD COLUMN verdict TEXT";
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (
                ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                // Already migrated — expected on every run after the first.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "baseline_check_results.verdict migration failed; baseline transitions fall back to the passed-only basis");
            }
        }

        /// <summary>
        /// Record a governance score snapshot. Computes HMAC-SHA256 chain hash
        /// and stores integrity record in report_integrity table.
        /// </summary>
        public long RecordGovernanceScore(string serverName, GovernanceScore score)
        {
            long historyId;
            string recordedAt;

            lock (_writeLock)
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var transaction = conn.BeginTransaction();

                // Insert governance snapshot
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO governance_history
                            (server_name, overall_score, band, security_score, performance_score,
                             reliability_score, compliance_score, cost_score,
                             total_findings, passed_findings, failed_findings, is_indicative)
                        VALUES
                            (@server, @overall, @band, @sec, @perf, @rel, @comp, @cost,
                             @total, @passed, @failed, @indicative);
                        SELECT last_insert_rowid();
                    ";
                    cmd.Parameters.AddWithValue("@server", serverName);
                    cmd.Parameters.AddWithValue("@overall", score.Overall);
                    cmd.Parameters.AddWithValue("@band", score.Band.ToString());
                    cmd.Parameters.AddWithValue("@sec", GetCategoryScore(score, "Security"));
                    cmd.Parameters.AddWithValue("@perf", GetCategoryScore(score, "Performance"));
                    cmd.Parameters.AddWithValue("@rel", GetCategoryScore(score, "Reliability"));
                    cmd.Parameters.AddWithValue("@comp", GetCategoryScore(score, "Compliance"));
                    cmd.Parameters.AddWithValue("@cost", GetCategoryScore(score, "Cost"));
                    cmd.Parameters.AddWithValue("@total", score.TotalFindings);
                    cmd.Parameters.AddWithValue("@passed", score.PassedFindings);
                    cmd.Parameters.AddWithValue("@failed", score.FailedFindings);
                    cmd.Parameters.AddWithValue("@indicative", score.IsIndicative ? 1 : 0);
                    historyId = (long)(cmd.ExecuteScalar() ?? 0);
                }

                // Get recorded_at timestamp
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = "SELECT recorded_at FROM governance_history WHERE id = @id";
                    cmd.Parameters.AddWithValue("@id", historyId);
                    recordedAt = cmd.ExecuteScalar()?.ToString() ?? DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
                }

                // Compute integrity hash
                var payload = JsonSerializer.Serialize(new
                {
                    id = historyId,
                    server = serverName,
                    score.Overall,
                    band = score.Band.ToString(),
                    total = score.TotalFindings,
                    passed = score.PassedFindings,
                    failed = score.FailedFindings,
                    recordedAt
                });

                // The link is read from the stored tail INSIDE this transaction, under _writeLock, never from memory: a
                // verification that could not complete at startup must not make the next write link from "" and so
                // manufacture a "chain broken" finding (lane bundle-governance-history-honesty, M1;
                // GovernanceIntegrityChainTests).
                string previousChain;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = "SELECT chain_hash FROM report_integrity ORDER BY id DESC LIMIT 1;";
                    previousChain = cmd.ExecuteScalar() as string ?? string.Empty;
                }

                var payloadHash = ComputeHmacHex(payload);
                var chainInput = previousChain + payloadHash;
                var chainHash = ComputeHmacHex(chainInput);

                // Insert integrity record
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO report_integrity
                            (report_type, report_id, recorded_at, payload_hash, previous_hash, chain_hash, server_name)
                        VALUES
                            ('governance', @reportId, @recordedAt, @payloadHash, @prevHash, @chainHash, @server);
                    ";
                    cmd.Parameters.AddWithValue("@reportId", historyId);
                    cmd.Parameters.AddWithValue("@recordedAt", recordedAt);
                    cmd.Parameters.AddWithValue("@payloadHash", payloadHash);
                    cmd.Parameters.AddWithValue("@prevHash", previousChain.Length > 0 ? previousChain : DBNull.Value);
                    cmd.Parameters.AddWithValue("@chainHash", chainHash);
                    cmd.Parameters.AddWithValue("@server", serverName);
                    cmd.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            _logger.LogInformation("Governance score recorded for {Server}: {Score:F1} ({Band})",
                serverName, score.Overall, score.Band);
            return historyId;
        }

        /// <summary>
        /// Record compliance coverage snapshot for a specific framework.
        /// </summary>
        public void RecordComplianceCoverage(string serverName, string framework,
            string controlId, string controlName, int checksTotal, int checksPassed)
        {
            var coveragePct = checksTotal > 0 ? (double)checksPassed / checksTotal * 100.0 : 0;

            lock (_writeLock)
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO compliance_history
                        (server_name, framework, control_id, control_name, checks_total, checks_passed, coverage_pct)
                    VALUES
                        (@server, @framework, @controlId, @controlName, @total, @passed, @pct);
                ";
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@framework", framework);
                cmd.Parameters.AddWithValue("@controlId", controlId);
                cmd.Parameters.AddWithValue("@controlName", controlName);
                cmd.Parameters.AddWithValue("@total", checksTotal);
                cmd.Parameters.AddWithValue("@passed", checksPassed);
                cmd.Parameters.AddWithValue("@pct", coveragePct);
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Get governance trend data for charting.
        /// </summary>
        public HistoryRead<List<GovernanceTrendPoint>> GetTrend(string serverName, int days = 90)
        {
            var results = new List<GovernanceTrendPoint>();
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT recorded_at, overall_score, band, security_score, performance_score,
                           reliability_score, compliance_score, cost_score,
                           total_findings, passed_findings, failed_findings
                    FROM governance_history
                    WHERE server_name = @server
                      AND recorded_at >= datetime('now', @days)
                    ORDER BY recorded_at ASC;
                ";
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@days", $"-{days} days");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    results.Add(new GovernanceTrendPoint
                    {
                        RecordedAt = reader.GetString(0),
                        OverallScore = reader.GetDouble(1),
                        Band = reader.GetString(2),
                        SecurityScore = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                        PerformanceScore = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                        ReliabilityScore = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                        ComplianceScore = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                        CostScore = reader.IsDBNull(7) ? null : reader.GetDouble(7),
                        TotalFindings = reader.GetInt32(8),
                        PassedFindings = reader.GetInt32(9),
                        FailedFindings = reader.GetInt32(10)
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read governance trend for {Server}", serverName);
                return HistoryRead.Failed(new List<GovernanceTrendPoint>(), ex);
            }
            return HistoryRead.Read(results);
        }

        /// <summary>
        /// Record a single check result for persistence across restarts.
        /// </summary>
        public void RecordCheckResult(string serverName, CheckResult result)
        {
            try
            {
                lock (_writeLock)
                {
                    using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT INTO check_results
                            (server_name, check_id, check_name, category, severity, passed, actual_value, expected_value, message, duration_ms, verdict, error_message, cannot_see, cannot_see_reason, offenders_json)
                        VALUES
                            (@server, @cid, @cname, @cat, @sev, @passed, @actual, @expected, @msg, @dur, @verdict, @err, @cs, @csr, @off);
                    ";
                    cmd.Parameters.AddWithValue("@server", serverName);
                    cmd.Parameters.AddWithValue("@cid", result.CheckId);
                    cmd.Parameters.AddWithValue("@cname", result.CheckName);
                    cmd.Parameters.AddWithValue("@cat", result.Category ?? "");
                    cmd.Parameters.AddWithValue("@sev", result.Severity ?? "");
                    cmd.Parameters.AddWithValue("@passed", result.Passed ? 1 : 0);
                    cmd.Parameters.AddWithValue("@actual", result.ActualValue);
                    cmd.Parameters.AddWithValue("@expected", result.ExpectedValue);
                    // M2 (lane bundle-governance-history-honesty): message, error and cannot-see reason are stored WHOLE (SQLite TEXT).
                    // A 500-character cut here dropped the partial-coverage clause of check messages. Guard: GovernanceHistoryRoundTripTests.
                    cmd.Parameters.AddWithValue("@msg", result.Message ?? "");
                    cmd.Parameters.AddWithValue("@dur", (int)result.DurationMs);
                    // Ruling #4: `passed` cannot encode the tier — PASS/SKIP/INFO/WARN all write 1.
                    cmd.Parameters.AddWithValue("@verdict", (object?)result.Verdict ?? DBNull.Value);
                    // NULL IS NOT AN ERROR: a null ErrorMessage is written as NULL, never as "" (the @msg
                    // line above turns null into ""; that shape here would turn every clean run into an error).
                    cmd.Parameters.AddWithValue("@err", result.ErrorMessage is null
                        ? DBNull.Value
                        : result.ErrorMessage);
                    // framework-m5 (O3b): the cannot-see state as its NAME (a string, never a number) and its reason.
                    cmd.Parameters.AddWithValue("@cs", result.CannotSee is { } cs ? cs.ToString() : DBNull.Value);
                    cmd.Parameters.AddWithValue("@csr", (object?)result.CannotSeeReason ?? DBNull.Value);
                    // M3: the object rows the result carried, so a result rebuilt from history names the same objects.
                    cmd.Parameters.AddWithValue("@off", OffendersJsonFor(result));
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                // Best-effort, but never silent: a lost history row is otherwise invisible.
                _logger.LogWarning(ex, "Failed to record check result {CheckId} for {Server} in governance history", result.CheckId, serverName);
            }
        }

        /// <summary>
        /// Load latest check results for a server (from most recent run within 7 days).
        /// An empty list when nothing is stored; CouldNotRead when the store failed (INV-H2).
        /// </summary>
        public HistoryRead<List<CheckResult>> LoadLatestCheckResults(string serverName, int daysBack = 7)
        {
            var results = new List<CheckResult>();
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    WITH latest AS (
                        SELECT recorded_at FROM check_results
                        WHERE server_name = @server
                          AND recorded_at >= datetime('now', @days)
                        ORDER BY id DESC LIMIT 1
                    )
                    SELECT check_id, check_name, category, severity, passed, actual_value, expected_value, message, verdict, error_message, cannot_see, cannot_see_reason, offenders_json
                    FROM check_results cr
                    INNER JOIN latest l ON cr.recorded_at = l.recorded_at
                    WHERE cr.server_name = @server
                    ORDER BY check_id;
                ";
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@days", $"-{daysBack} days");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var result = new CheckResult
                    {
                        InstanceName = serverName,
                        CheckId = reader.GetString(0),
                        CheckName = reader.GetString(1),
                        Category = reader.GetString(2),
                        Severity = reader.GetString(3),
                        Passed = reader.GetInt32(4) == 1,
                        ActualValue = reader.IsDBNull(5) ? 0 : (int)reader.GetDouble(5),
                        ExpectedValue = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                        Message = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        // Ruling #4: without this the rehydrated result is Passed=true/Verdict=null
                        // — a WARN indistinguishable from a PASS on every surface downstream.
                        Verdict = reader.IsDBNull(8) ? null : reader.GetString(8),
                        ErrorMessage = ReadErrorMessage(reader, 9),
                        // framework-m5 (O3b): rehydrate the cannot-see state; allow-listed in CheckOutcomeWriteCensusTests.
                        CannotSee = ReadCannotSee(reader, 10),
                        CannotSeeReason = ReadNullableText(reader, 11)
                    };
                    ApplyStoredOffenders(result, ReadNullableText(reader, 12));
                    results.Add(result);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load check results for {Server} from governance-history.db", serverName);
                return HistoryRead.Failed(new List<CheckResult>(), ex);
            }
            return HistoryRead.Read(results);
        }

        /// <summary>
        /// R1 (2026-07-07): last KNOWN result per check for a server — the newest row per
        /// check_id within <paramref name="daysBack"/>. Used to rehydrate the audit page
        /// after an app restart. Unlike <see cref="LoadLatestCheckResults"/> (whose join
        /// requires rows to share the exact same second), this tolerates runs whose rows
        /// span many seconds. <paramref name="newestRecordedAt"/> = most recent row's
        /// timestamp (UTC), or null when nothing was found. CouldNotRead when the store failed (INV-H2).
        /// </summary>
        public HistoryRead<List<CheckResult>> LoadLastKnownResults(string serverName, out DateTime? newestRecordedAt, int daysBack = 7)
        {
            var results = new List<CheckResult>();
            newestRecordedAt = null;
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                // SQLite bare-column semantics: with MAX(recorded_at) in the select list,
                // the non-aggregated columns come from the row carrying that max.
                cmd.CommandText = @"
                    SELECT check_id, check_name, category, severity, passed, actual_value, expected_value, message, MAX(recorded_at), verdict, error_message, cannot_see, cannot_see_reason, offenders_json
                    FROM check_results
                    WHERE server_name = @server AND recorded_at >= datetime('now', @days)
                    GROUP BY check_id
                    ORDER BY check_id;
                ";
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@days", $"-{daysBack} days");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var result = new CheckResult
                    {
                        InstanceName = serverName,
                        CheckId = reader.GetString(0),
                        CheckName = reader.GetString(1),
                        Category = reader.GetString(2),
                        Severity = reader.GetString(3),
                        Passed = reader.GetInt32(4) == 1,
                        ActualValue = reader.IsDBNull(5) ? 0 : (int)reader.GetDouble(5),
                        ExpectedValue = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                        Message = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        // Ruling #4 — index 9: MAX(recorded_at) occupies 8. This is the path the
                        // audit grid rehydrates from after a restart, so a dropped verdict here is
                        // exactly how a WARN turned into a green "✓ pass" the next morning.
                        Verdict = reader.IsDBNull(9) ? null : reader.GetString(9),
                        ErrorMessage = ReadErrorMessage(reader, 10),
                        // framework-m5 (O3b): rehydrate the cannot-see state; allow-listed in CheckOutcomeWriteCensusTests.
                        CannotSee = ReadCannotSee(reader, 11),
                        CannotSeeReason = ReadNullableText(reader, 12)
                    };
                    ApplyStoredOffenders(result, ReadNullableText(reader, 13));
                    results.Add(result);
                    if (!reader.IsDBNull(8) &&
                        DateTime.TryParse(reader.GetString(8),
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal |
                            System.Globalization.DateTimeStyles.AdjustToUniversal, out var ts) &&
                        (newestRecordedAt == null || ts > newestRecordedAt))
                    {
                        newestRecordedAt = ts;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load last-known check results for {Server}", serverName);
                newestRecordedAt = null;
                return HistoryRead.Failed(new List<CheckResult>(), ex);
            }
            return HistoryRead.Read(results);
        }

        /// <summary>
        /// Return the recorded history for a single check across all servers, ordered by time.
        /// Used by the per-check trend drill-down (/checks/trend/{checkId}).
        /// </summary>
        public HistoryRead<List<CheckHistoryPoint>> GetCheckHistory(string checkId, int days = 90)
        {
            var points = new List<CheckHistoryPoint>();
            if (string.IsNullOrWhiteSpace(checkId)) return HistoryRead.Read(points);
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT server_name, recorded_at, passed, actual_value, severity, check_name, category, verdict, message, error_message
                    FROM check_results
                    WHERE check_id = @cid
                      AND recorded_at >= datetime('now', @days)
                    ORDER BY recorded_at ASC;
                ";
                cmd.Parameters.AddWithValue("@cid", checkId);
                cmd.Parameters.AddWithValue("@days", $"-{days} days");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    points.Add(new CheckHistoryPoint
                    {
                        Server = reader.GetString(0),
                        RecordedAt = reader.GetString(1),
                        Passed = reader.GetInt32(2) == 1,
                        ActualValue = reader.IsDBNull(3) ? (double?)null : reader.GetDouble(3),
                        Severity = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        CheckName = reader.IsDBNull(5) ? "" : reader.GetString(5),
                        Category = reader.IsDBNull(6) ? "" : reader.GetString(6),
                        Verdict = reader.IsDBNull(7) ? null : reader.GetString(7),
                        Message = reader.IsDBNull(8) ? "" : reader.GetString(8),
                        ErrorMessage = ReadErrorMessage(reader, 9),
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read check history for {CheckId}", checkId);
                return HistoryRead.Failed(new List<CheckHistoryPoint>(), ex);
            }
            return HistoryRead.Read(points);
        }

        /// <summary>
        /// Return the distinct check IDs that have at least one recorded row in the given window.
        /// Used by <see cref="CheckTrendLinks"/> so finding rows link to <c>/checks/trend/{checkId}</c>
        /// only when the trend page has history to show (INV-3).
        /// </summary>
        public HistoryRead<HashSet<string>> GetCheckIdsWithHistory(int days = 90)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT check_id FROM check_results WHERE recorded_at >= datetime('now', @days);";
                cmd.Parameters.AddWithValue("@days", $"-{days} days");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                    {
                        var id = reader.GetString(0);
                        if (!string.IsNullOrWhiteSpace(id))
                            ids.Add(id);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read check IDs with history");
                return HistoryRead.Failed(new HashSet<string>(StringComparer.Ordinal), ex);
            }
            return HistoryRead.Read(ids);
        }

        /// <summary>
        /// Verify the integrity chain. Returns list of any broken links.
        /// </summary>
        public List<IntegrityViolation> VerifyIntegrityChain()
        {
            var violations = new List<IntegrityViolation>();
            // Reset first, so neither property can describe an OLDER verification when this one throws.
            IntegrityHeadUnverifiable = false;
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT id, report_type, report_id, payload_hash, previous_hash, chain_hash, server_name, recorded_at
                    FROM report_integrity
                    ORDER BY id ASC;
                ";

                string expectedPrevious = string.Empty;
                // Counted, not assumed: the "verified" log line names this number, and a chain
                // walked over zero records must not read the same as one walked over thousands.
                var recordsVerified = 0;
                var headUnverifiable = false;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    recordsVerified++;
                    var id = reader.GetInt64(0);
                    var reportType = reader.GetString(1);
                    var reportId = reader.GetInt64(2);
                    var payloadHash = reader.GetString(3);
                    var previousHash = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                    var chainHash = reader.GetString(5);
                    var serverName = reader.IsDBNull(6) ? "" : reader.GetString(6);
                    var recordedAt = reader.IsDBNull(7) ? "" : reader.GetString(7);

                    // M1(b): the oldest SURVIVING record links to a predecessor that is no longer stored (an install whose
                    // earlier records were purged before lane bundle-governance-history-honesty stopped purging this table,
                    // or the one-time legacy-offset sweep). Its link cannot be checked, so the head is reported as
                    // could-not-verify, never as tampering; the chain is anchored on that link and the rest verified normally.
                    if (recordsVerified == 1 && previousHash.Length > 0)
                    {
                        headUnverifiable = true;
                        expectedPrevious = previousHash;
                    }

                    // Verify previous hash matches
                    if (previousHash != expectedPrevious)
                    {
                        violations.Add(new IntegrityViolation
                        {
                            IntegrityId = id,
                            ReportType = reportType,
                            ReportId = reportId,
                            ServerName = serverName,
                            RecordedAt = recordedAt,
                            ExpectedPrevious = expectedPrevious,
                            ActualPrevious = previousHash,
                            Message = "Previous hash mismatch — chain broken at this point"
                        });
                    }

                    // Verify chain hash
                    var expectedChain = ComputeHmacHex(expectedPrevious + payloadHash);
                    if (expectedChain != chainHash)
                    {
                        violations.Add(new IntegrityViolation
                        {
                            IntegrityId = id,
                            ReportType = reportType,
                            ReportId = reportId,
                            ServerName = serverName,
                            RecordedAt = recordedAt,
                            Message = "Chain hash mismatch — record may have been tampered with"
                        });
                    }

                    expectedPrevious = chainHash;
                }

                IntegrityBroken = violations.Count > 0;
                IntegrityHeadUnverifiable = headUnverifiable;
                if (headUnverifiable)
                    _logger.LogWarning(
                        "Governance integrity chain: the oldest stored record links to an earlier record that was purged, so the chain's head could not be verified; the {Records} stored record(s) were verified from that point",
                        recordsVerified);

                // 2026-08-05: the "verified" line bound the {Count} placeholder to the STRING
                // "intact"/"broken" instead of a count, so it rendered "verified - intact
                // records, no violations" and the record count never appeared. A chain verified
                // over zero records logged exactly the same sentence as one verified over
                // thousands, which is the worst version of this defect: reassurance with no
                // measurement behind it. Both branches now name what was actually walked.
                if (violations.Count > 0)
                    _logger.LogWarning(
                        "Governance integrity chain: {Violations} violation(s) across {Records} record(s)",
                        violations.Count, recordsVerified);
                else if (recordsVerified == 0)
                    _logger.LogInformation(
                        "Governance integrity chain holds no records yet, so nothing was verified");
                else
                    _logger.LogInformation(
                        "Governance integrity chain verified intact across {Records} record(s)",
                        recordsVerified);
            }
            catch (Exception ex)
            {
                // M1(a): could not verify is its own state. It is neither a tamper finding nor an intact chain.
                IntegrityBroken = null;
                _logger.LogError(ex,
                    "Could not verify the governance integrity chain: this is neither a tamper finding nor an intact chain; {Violations} violation(s) were seen before the read failed",
                    violations.Count);
            }
            return violations;
        }

        /// <summary>
        /// DE-C2: One-shot startup sweep that removes rows written by earlier builds using
        /// DateTime.UtcNow.ToString("o"), which appends "+00:00". Those rows never matched
        /// the SQLite <c>datetime('now', '-N days')</c> purge because SQLite's datetime()
        /// compares lexically and the suffix breaks the comparison.
        /// Safe to re-run — rows already purged are gone, no duplicate effect.
        /// Gated by a .vacuum_marker table so it only runs once per install.
        /// </summary>
        private void PurgeLegacyOffsetRows()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);

                // Create the once-run marker table if it doesn't exist.
                using (var mk = conn.CreateCommand())
                {
                    mk.CommandText = "CREATE TABLE IF NOT EXISTS _legacy_offset_purge_marker (ran_at TEXT);";
                    mk.ExecuteNonQuery();
                }

                // Check if we've already run.
                using (var chk = conn.CreateCommand())
                {
                    chk.CommandText = "SELECT COUNT(*) FROM _legacy_offset_purge_marker;";
                    var already = Convert.ToInt32(chk.ExecuteScalar());
                    if (already > 0) return;
                }

                // Delete rows with the ISO-8601 offset suffix. Never report_integrity (lane bundle-governance-history-honesty,
                // M1(b)): this sweep selects by a timestamp pattern, not by position, so it could remove a MIDDLE link of
                // the chain and leave a gap the verifier would report as tampering.
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    DELETE FROM governance_history  WHERE recorded_at LIKE '%+00:00';
                    DELETE FROM compliance_history  WHERE recorded_at LIKE '%+00:00';
                    DELETE FROM check_results       WHERE recorded_at LIKE '%+00:00';
                ";
                var deleted = cmd.ExecuteNonQuery();
                _logger.LogInformation(
                    "[DE-C2] Legacy offset-suffix purge: removed {Count} rows with '+00:00' recorded_at",
                    deleted);

                // Mark as done.
                using var mark = conn.CreateCommand();
                mark.CommandText = "INSERT INTO _legacy_offset_purge_marker (ran_at) VALUES (@now);";
                mark.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
                mark.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DE-C2] Legacy offset-suffix purge failed (non-fatal)");
            }
        }

        // Internal (not private) for test visibility (InternalsVisibleTo SQLTriage.Tests): GovernanceIntegrityChainTests runs it.
        internal void PurgeOldRecords()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                var daysParam = $"-{_retentionDays} days";

                // DE-C5: Execute each DELETE separately so ExecuteNonQuery() returns the
                // actual rowcount for that table (batched multi-statement returns only the
                // last statement's count, making the log misleading).
                // report_integrity is NOT purged (lane bundle-governance-history-honesty, M1(b)): deleting the chain's
                // oldest links made the next verification report its own retention as tampering. Its rows are small.
                int totalDeleted = 0;
                foreach (var table in new[] { "governance_history", "compliance_history", "check_results" })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"DELETE FROM {table} WHERE recorded_at < datetime('now', @days);";
                    cmd.Parameters.AddWithValue("@days", daysParam);
                    totalDeleted += cmd.ExecuteNonQuery();
                }

                if (totalDeleted > 0)
                    _logger.LogInformation("Purged {Count} old governance history records", totalDeleted);
                // DE-C3: reclaim space after purge, through the one helper (census GovernanceHistoryPurgeVacuumCensusTests).
                // S29 (lane wait-history-five-minute-sums, gate G2): in guarded batches, like the wait-history purges on this
                // same file, so free pages a deferred return or a compaction left are never returned in one unbounded pass.
                var pages = SqliteIncrementalVacuum.Run(conn, conn.DataSource, FreeDiskProbe ?? SqliteCipherHelper.FreeDiskBytes);
                if (pages.Deferred)
                    _logger.LogInformation("Governance history purge left {Left} free pages in the file ({Why}); the next purge returns them",
                        pages.Left, pages.Stop);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to purge old governance history");
            }
        }

        private string ComputeHmacHex(string input)
        {
            using var hmac = new HMACSHA256(_hmacKey);
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static double GetCategoryScore(GovernanceScore score, string dimension)
        {
            return score.Categories.TryGetValue(dimension, out var cat) ? cat.CappedScore : 0;
        }

        // ── Health Score & Risk Rating (Strategic #7) ──────────────────────────

        /// <summary>
        /// Persists a daily health score snapshot (once per UTC day per server).
        /// Uses INSERT OR REPLACE so a re-run on the same day overwrites the earlier value.
        /// </summary>
        public void RecordHealthScore(string serverName, int compositeScore, HealthScoreBreakdown breakdown)
        {
            try
            {
                var dateKey = DateTime.UtcNow.ToString("yyyy-MM-dd");
                lock (_writeLock)
                {
                    using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT OR REPLACE INTO health_score_history
                            (server_name, recorded_date, composite_score,
                             perf_score, compliance_score, security_score,
                             resource_score, blocking_score)
                        VALUES
                            (@srv, @date, @comp,
                             @perf, @compl, @sec,
                             @res, @blk);";
                    cmd.Parameters.AddWithValue("@srv", serverName);
                    cmd.Parameters.AddWithValue("@date", dateKey);
                    cmd.Parameters.AddWithValue("@comp", compositeScore);
                    cmd.Parameters.AddWithValue("@perf", breakdown.Performance.Score);
                    cmd.Parameters.AddWithValue("@compl", breakdown.Compliance.Score);
                    cmd.Parameters.AddWithValue("@sec", breakdown.Security.Score);
                    cmd.Parameters.AddWithValue("@res", breakdown.Resource.Score);
                    cmd.Parameters.AddWithValue("@blk", breakdown.Blocking.Score);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to record health score for {Server}", serverName);
            }
        }

        /// <summary>
        /// Returns the most recent composite health score recorded on or after
        /// <paramref name="fromDate"/>, or null if no row exists; CouldNotRead when the store failed (INV-H2).
        /// </summary>
        /// <param name="beforeDate">
        /// EXCLUSIVE upper bound, or null for none (the original behaviour, which every caller
        /// wanting "the latest persisted score" wants).
        ///
        /// <para>A caller computing a day-over-day TREND must pass today's date here. Snapshots are
        /// keyed by date and <see cref="RecordHealthScore"/> writes today's on the first assessment
        /// of each UTC day, so an unbounded "on or after yesterday" query returns TODAY'S OWN ROW
        /// from that moment onward — and the trend then compared a score with itself and reported
        /// "Stable" forever (found 2026-08-08 while rendering the SR-11 fix; the fix to the chip
        /// would otherwise have printed a self-comparison for the whole day after the first load).</para>
        /// </param>
        public async Task<HistoryRead<int?>> GetLatestHealthScoreAsync(
            string serverName, DateTime fromDate, DateTime? beforeDate = null)
        {
            try
            {
                var dateKey = fromDate.ToString("yyyy-MM-dd");
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = beforeDate == null
                    ? @"
                    SELECT composite_score
                    FROM health_score_history
                    WHERE server_name   = @srv
                      AND recorded_date >= @date
                    ORDER BY recorded_date DESC
                    LIMIT 1;"
                    : @"
                    SELECT composite_score
                    FROM health_score_history
                    WHERE server_name   = @srv
                      AND recorded_date >= @date
                      AND recorded_date <  @before
                    ORDER BY recorded_date DESC
                    LIMIT 1;";
                cmd.Parameters.AddWithValue("@srv", serverName);
                cmd.Parameters.AddWithValue("@date", dateKey);
                if (beforeDate != null)
                    cmd.Parameters.AddWithValue("@before", beforeDate.Value.ToString("yyyy-MM-dd"));
                var result = await cmd.ExecuteScalarAsync();
                return HistoryRead.Read(result == null || result == DBNull.Value
                    ? (int?)null
                    : Convert.ToInt32(result));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GetLatestHealthScoreAsync failed for {Server}", serverName);
                return HistoryRead.Failed<int?>(null, ex);
            }
        }

        /// <summary>
        /// Returns the last <paramref name="days"/> daily health score snapshots for a server,
        /// oldest-first, for trend sparkline rendering.
        /// </summary>
        public HistoryRead<List<HealthScoreTrendPoint>> GetHealthScoreTrend(string serverName, int days = 30)
        {
            var rows = new List<HealthScoreTrendPoint>();
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT recorded_date, composite_score,
                           perf_score, compliance_score, security_score,
                           resource_score, blocking_score
                    FROM health_score_history
                    WHERE server_name   = @srv
                      AND recorded_date >= date('now', @days)
                    ORDER BY recorded_date ASC;";
                cmd.Parameters.AddWithValue("@srv", serverName);
                cmd.Parameters.AddWithValue("@days", $"-{days} days");
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    rows.Add(new HealthScoreTrendPoint
                    {
                        RecordedDate = rdr.GetString(0),
                        CompositeScore = rdr.GetInt32(1),
                        PerfScore = rdr.IsDBNull(2) ? 0 : rdr.GetInt32(2),
                        ComplianceScore = rdr.IsDBNull(3) ? 0 : rdr.GetInt32(3),
                        SecurityScore = rdr.IsDBNull(4) ? 0 : rdr.GetInt32(4),
                        ResourceScore = rdr.IsDBNull(5) ? 0 : rdr.GetInt32(5),
                        BlockingScore = rdr.IsDBNull(6) ? 0 : rdr.GetInt32(6),
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GetHealthScoreTrend failed for {Server}", serverName);
                return HistoryRead.Failed(new List<HealthScoreTrendPoint>(), ex);
            }
            return HistoryRead.Read(rows);
        }

        // ── P3: Baseline ("gospel") + Fail→Pass / Pass→Fail transitions ────────

        /// <summary>
        /// Freezes a baseline for a server from the supplied check results. The first
        /// baseline is the immutable "gospel" first assessment; later calls are explicit
        /// re-baselines (milestones) — they supersede the previous active baseline rather
        /// than mutate it. Pass a <paramref name="reason"/> on re-baseline; leave it null
        /// for the very first capture. Returns the new baseline id, or 0 on failure.
        ///
        /// Idempotent on intent only — calling twice creates two baselines; callers should
        /// gate the first capture with <see cref="HasBaseline"/> and reserve later calls
        /// for deliberate re-baseline actions.
        /// </summary>
        public long RecordBaseline(string serverName, int compositeScore,
            IReadOnlyList<CheckResult> results, string? reason = null)
        {
            if (string.IsNullOrWhiteSpace(serverName)) return 0;
            results ??= System.Array.Empty<CheckResult>();
            // INV-1 (lane cache-key-narrower-than-its-rows): keep at most one result per non-blank CheckId (Ordinal),
            // picking the newest ExecutedAt (on an exact tie, the first in the list wins because the hot list is newest-first).
            // Blank CheckIds are kept as-is so total_checks changes only by removed duplicates.
            if (results.Count > 1)
            {
                var newestByCheckId = new Dictionary<string, CheckResult>(StringComparer.Ordinal);
                foreach (var r in results)
                {
                    if (string.IsNullOrWhiteSpace(r.CheckId)) continue;
                    if (!newestByCheckId.TryGetValue(r.CheckId, out var kept) || r.ExecutedAt > kept.ExecutedAt)
                        newestByCheckId[r.CheckId] = r;
                }
                var deduped = new List<CheckResult>(results.Count);
                var emitted = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in results)
                {
                    if (string.IsNullOrWhiteSpace(r.CheckId))
                        deduped.Add(r);
                    else if (emitted.Add(r.CheckId))
                        deduped.Add(newestByCheckId[r.CheckId]);
                }
                results = deduped; // INV-1: apply de-duplicated baseline list
            }
            // 2026-07-16: moved to SCORED basis (CheckClassification.IsScorable + CountsAsPass)
            // instead of raw r.Passed — previously this counted a SKIP-via-permission-error
            // (Passed=true) as "passed" and a genuine execution error (Passed=false) as "failed",
            // inconsistent with the main governance trend table above (RecordGovernanceScore,
            // :241-243) which persists score.PassedFindings/score.FailedFindings — the SCORED
            // subset. SEMANTIC CHANGE, forward-only: baselines recorded before this change carry
            // the OLD raw-basis counts; there is no silent backfill — a re-baseline is required to
            // get a scored-basis snapshot (precedent: the 2026-07-12 build-counter re-base was
            // documented, not silently rewritten either). total_checks below stays the RAW total
            // (unchanged) — same TotalFindings-vs-PassedFindings+FailedFindings gap governance
            // already has for SKIP/INFO results.
            var scorable = results.Where(CheckClassification.IsScorable).ToList();
            var passed = scorable.Count(CheckClassification.CountsAsPass);
            var failed = scorable.Count(r => !CheckClassification.CountsAsPass(r));

            try
            {
                lock (_writeLock)
                {
                    using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                    using var tx = conn.BeginTransaction();

                    // Supersede any currently-active baseline for this server.
                    using (var sup = conn.CreateCommand())
                    {
                        sup.Transaction = tx;
                        sup.CommandText = "UPDATE baselines SET is_active = 0 WHERE server_name = @srv AND is_active = 1;";
                        sup.Parameters.AddWithValue("@srv", serverName);
                        sup.ExecuteNonQuery();
                    }

                    long baselineId;
                    using (var ins = conn.CreateCommand())
                    {
                        ins.Transaction = tx;
                        ins.CommandText = @"
                            INSERT INTO baselines
                                (server_name, reason, composite_score, total_checks, passed_checks, failed_checks, is_active)
                            VALUES
                                (@srv, @reason, @comp, @total, @passed, @failed, 1);
                            SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@srv", serverName);
                        ins.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
                        ins.Parameters.AddWithValue("@comp", compositeScore);
                        ins.Parameters.AddWithValue("@total", results.Count);
                        ins.Parameters.AddWithValue("@passed", passed);
                        ins.Parameters.AddWithValue("@failed", failed);
                        baselineId = (long)(ins.ExecuteScalar() ?? 0L);
                    }

                    using (var ins = conn.CreateCommand())
                    {
                        ins.Transaction = tx;
                        ins.CommandText = @"
                            INSERT OR REPLACE INTO baseline_check_results
                                (baseline_id, check_id, check_name, category, severity, passed, effort_hours, verdict, cannot_see, cannot_see_reason)
                            VALUES
                                (@bid, @cid, @cname, @cat, @sev, @passed, @effort, @verdict, @cs, @csr);";
                        var pBid = ins.Parameters.Add("@bid", SqliteType.Integer);
                        var pCid = ins.Parameters.Add("@cid", SqliteType.Text);
                        var pName = ins.Parameters.Add("@cname", SqliteType.Text);
                        var pCat = ins.Parameters.Add("@cat", SqliteType.Text);
                        var pSev = ins.Parameters.Add("@sev", SqliteType.Text);
                        var pPass = ins.Parameters.Add("@passed", SqliteType.Integer);
                        var pEffort = ins.Parameters.Add("@effort", SqliteType.Real);
                        // B1: freeze the classification tier alongside the pass bit. A baseline row
                        // whose result was WARN/SKIP/INFO carried no assertion about the control,
                        // and only this column can say so after the fact.
                        var pVerdict = ins.Parameters.Add("@verdict", SqliteType.Text);
                        // framework-m5 (O3b): the cannot-see state frozen with the baseline, beside its legacy token.
                        var pCannotSee = ins.Parameters.Add("@cs", SqliteType.Text);
                        var pCannotSeeReason = ins.Parameters.Add("@csr", SqliteType.Text);
                        pBid.Value = baselineId;
                        foreach (var r in results)
                        {
                            if (string.IsNullOrWhiteSpace(r.CheckId)) continue;
                            pCid.Value = r.CheckId;
                            pName.Value = r.CheckName ?? "";
                            pCat.Value = r.Category ?? "";
                            pSev.Value = r.Severity ?? "";
                            pPass.Value = r.Passed ? 1 : 0;
                            pEffort.Value = r.EffortHours;
                            pVerdict.Value = (object?)BaselineVerdictFor(r) ?? DBNull.Value;
                            pCannotSee.Value = r.CannotSee is { } bcs ? bcs.ToString() : DBNull.Value;
                            pCannotSeeReason.Value = (object?)r.CannotSeeReason ?? DBNull.Value;
                            ins.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();
                    _logger.LogInformation(
                        "Baseline {Id} recorded for {Server}: {Passed}/{Total} passed, score {Score}{Reason}",
                        baselineId, serverName, passed, results.Count, compositeScore,
                        reason == null ? " (first/gospel)" : $" (re-baseline: {reason})");
                    return baselineId;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to record baseline for {Server}", serverName);
                return 0;
            }
        }

        /// <summary>True when an active baseline already exists for the server; CouldNotRead when the store failed
        /// (INV-H2): a failed read is not "no baseline".</summary>
        public HistoryRead<bool> HasBaseline(string serverName)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM baselines WHERE server_name = @srv AND is_active = 1;";
                cmd.Parameters.AddWithValue("@srv", serverName);
                return HistoryRead.Read(Convert.ToInt32(cmd.ExecuteScalar() ?? 0) > 0);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HasBaseline failed for {Server}", serverName);
                return HistoryRead.Failed(false, ex);
            }
        }

        /// <summary>
        /// The active baseline read, telling "could not read" from "nothing there" (finding C1-H1, lane
        /// gemini-tables-build batch 2, 2026-11-04). INVARIANT: a failed read is never reported as "no
        /// baseline"; since governance-history.db refuses when its key is lost, every read fails, and a
        /// reader that folded the failure into "none" would show the never-baselined page and let the
        /// next full run freeze a new baseline over the stored one. Readers that must tell the two apart
        /// use this: the baseline page (Pages/BaselineProgress.razor) and the first-baseline freeze
        /// (<see cref="FreezeFirstBaselineIfNone"/>). Since lane bundle-history-stores-honest every other read of this
        /// service returns <see cref="HistoryRead{T}"/> (INV-H2; census HistoryReadCensusTests). Pinned by
        /// GovernanceHistoryKeyLossTests.
        /// </summary>
        public BaselineLookup LookupActiveBaseline(string serverName)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT id, captured_at, reason, composite_score, total_checks, passed_checks, failed_checks
                    FROM baselines
                    WHERE server_name = @srv AND is_active = 1
                    ORDER BY id DESC LIMIT 1;";
                cmd.Parameters.AddWithValue("@srv", serverName);
                using var rdr = cmd.ExecuteReader();
                if (!rdr.Read()) return BaselineLookup.None;
                return BaselineLookup.Found(new BaselineSummary
                {
                    BaselineId = rdr.GetInt64(0),
                    ServerName = serverName,
                    CapturedAt = rdr.GetString(1),
                    Reason = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                    CompositeScore = rdr.GetInt32(3),
                    TotalChecks = rdr.GetInt32(4),
                    PassedChecks = rdr.GetInt32(5),
                    FailedChecks = rdr.GetInt32(6),
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GetActiveBaseline failed for {Server}", serverName);
                return BaselineLookup.CouldNotRead(storeRefused: ex is SqliteCipherHelper.StoreRefusedException);
            }
        }

        /// <summary>
        /// Freezes the first baseline for <paramref name="serverName"/> only when the read says there is
        /// none. INVARIANT: a baseline read that failed never leads to a freeze (finding C1-H1); under a
        /// refused store the stored baseline stays the baseline and no new one is frozen in its place.
        /// <paramref name="compositeScore"/> is evaluated only when a freeze is attempted. Called by
        /// CheckExecutionService.MaybeFreezeFirstBaseline. Pinned by
        /// GovernanceHistoryKeyLossTests.A_lost_key_never_freezes_a_new_first_baseline and
        /// GovernanceHistoryKeyLossTests.A_readable_store_freezes_the_first_baseline_once.
        /// </summary>
        public FirstBaselineFreeze FreezeFirstBaselineIfNone(
            string serverName, Func<int> compositeScore, IReadOnlyList<CheckResult> results)
        {
            var lookup = LookupActiveBaseline(serverName);
            switch (lookup.State)
            {
                case BaselineReadState.Found:
                    return FirstBaselineFreeze.AlreadyFrozen;
                case BaselineReadState.CouldNotRead:
                    return FirstBaselineFreeze.CouldNotRead;
            }
            return RecordBaseline(serverName, compositeScore(), results, reason: null) > 0
                ? FirstBaselineFreeze.Frozen
                : FirstBaselineFreeze.Failed;
        }

        /// <summary>
        /// Computes the rock-solid (no-estimation) transitions between the server's active
        /// baseline and a current set of check results: which checks moved Fail→Pass
        /// (resolved), Pass→Fail (regressed), newly-appeared failing, and disappeared.
        /// Health-delta = current composite − baseline composite. Returns a null value if the
        /// server has no active baseline, and CouldNotRead (INV-H2) when the baseline or its checks
        /// could not be read: a failed read is never "no baseline" (critic C11).
        /// </summary>
        public HistoryRead<CheckTransitionResult?> ComputeTransitions(
            string serverName, IReadOnlyList<CheckResult> current, int currentCompositeScore)
        {
            var lookup = LookupActiveBaseline(serverName);
            if (lookup.State == BaselineReadState.CouldNotRead)
                return HistoryRead<CheckTransitionResult?>.Failed(null, lookup.StoreRefused);
            var baseline = lookup.Baseline;
            if (baseline == null) return HistoryRead.Read<CheckTransitionResult?>(null);
            current ??= System.Array.Empty<CheckResult>();

            var checks = LoadBaselineChecks(baseline.BaselineId);
            if (checks.CouldNotRead)
                return HistoryRead<CheckTransitionResult?>.Failed(null, checks.StoreRefused);
            var baselineMap = checks.Value;
            // Last-writer-wins de-dup so a check that appears twice in a run doesn't double-count.
            var currentMap = new Dictionary<string, CheckResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in current)
            {
                if (string.IsNullOrWhiteSpace(r.CheckId)) continue;
                currentMap[r.CheckId] = r;
            }

            var result = new CheckTransitionResult
            {
                ServerName = serverName,
                BaselineId = baseline.BaselineId,
                BaselineCapturedAt = baseline.CapturedAt,
                BaselineCompositeScore = baseline.CompositeScore,
                CurrentCompositeScore = currentCompositeScore,

                // A3 (2026-07-20): counted BEFORE any transition is classified, over the whole
                // frozen baseline rather than only the rows that happened to transition — the
                // caveat is a property of the baseline, and it must appear even on a run where
                // nothing moved.
                BaselineCheckCount     = baselineMap.Count,
                UntieredBaselineChecks = baselineMap.Count(kv => !kv.Value.TierRecorded),
            };

            // B1 (2026-07-20) — classification is VERDICT-AWARE on both sides.
            //
            // The rule, once: a transition can only be asserted between two ASSERTIONS. WARN, SKIP
            // and INFO all ride Passed=true (ruling #4 for WARN; CheckExecutionService for the
            // other two) but none of them asserts anything about the control. Comparing the raw
            // Passed bit therefore read "fail → could-not-assess" as a green Fail→Pass RESOLVED —
            // selling a check that LOST VISIBILITY as a check that got FIXED, and summing its
            // effort hours into the client-facing "remediation delivered" figure.
            foreach (var (checkId, cur) in currentMap)
            {
                var curAsserts = CheckClassification.IsScorable(cur);

                if (baselineMap.TryGetValue(checkId, out var wasAt))
                {
                    if (!curAsserts)
                    {
                        // Lost the ability to assess. NOT resolved (it was never shown correct) and
                        // NOT regressed (the config did not get worse — we stopped being able to
                        // tell). Only a transition if the baseline actually held an assertion;
                        // unassessable → unassessable is steady state, not news.
                        if (wasAt.HasAssertion)
                            result.Unassessable.Add(ToTransition(checkId, cur, wasAt.Passed));
                    }
                    else if (!wasAt.HasAssertion)
                    {
                        // Gained visibility over a check the baseline could not assess. A failure
                        // found here is newly ESTABLISHED, not a regression from a state we never
                        // observed; a pass here cannot be claimed as "resolved" for the same reason.
                        if (!cur.Passed)
                            result.NewlyFailing.Add(ToTransition(checkId, cur));
                    }
                    else if (!wasAt.Passed && cur.Passed)
                    {
                        // A3: carries whether the BASELINE side of this comparison recorded a tier.
                        // On an untiered row the "fail at baseline" is the raw passed bit and
                        // nothing more — see CheckTransition.BaselineTierUnknown.
                        result.Resolved.Add(ToBaselineTransition(checkId, cur, wasAt));   // Fail → Pass
                    }
                    else if (wasAt.Passed && !cur.Passed)
                    {
                        result.Regressed.Add(ToBaselineTransition(checkId, cur, wasAt));  // Pass → Fail
                    }
                }
                else if (curAsserts && !cur.Passed)
                {
                    // Check not in baseline (added to corpus, or first time evaluated) and failing now.
                    result.NewlyFailing.Add(ToTransition(checkId, cur));
                }
            }

            // Checks present+failing at baseline that are no longer in the current run —
            // can't assert resolved (might just not have run), so report separately. Keyed on a
            // baseline row that actually ASSERTED a failure — a baseline WARN/SKIP/INFO never
            // asserted one, so it can't be a "failing at baseline" we claim has disappeared.
            foreach (var (checkId, wasAt) in baselineMap)
            {
                if (wasAt.HasAssertion && !wasAt.Passed && !currentMap.ContainsKey(checkId))
                    result.DisappearedFailing.Add(new CheckTransition { CheckId = checkId });
            }

            return HistoryRead.Read<CheckTransitionResult?>(result);
        }

        private static CheckTransition ToTransition(string checkId, CheckResult r) => new()
        {
            CheckId = checkId,
            CheckName = r.CheckName ?? "",
            Category = r.Category ?? "",
            Severity = r.Severity ?? "",
            EffortHours = r.EffortHours,
            Verdict = r.Verdict,
        };

        /// <summary>B1: an Unassessable transition additionally carries which side of the line the
        /// baseline held it on, so the page can distinguish "was failing at baseline and we can no
        /// longer confirm it was fixed" (urgent) from "was passing and we can no longer confirm it
        /// still is" (a watch item) — instead of a bare shrug.</summary>
        private static CheckTransition ToTransition(string checkId, CheckResult r, bool baselineWasPassing)
        {
            var t = ToTransition(checkId, r);
            t.BaselineWasPassing = baselineWasPassing;
            return t;
        }

        /// <summary>A3 (2026-07-20): a Resolved/Regressed transition, tagged with whether the
        /// baseline row it was compared against actually recorded a verdict tier. See
        /// <see cref="CheckTransition.BaselineTierUnknown"/> for why that matters.</summary>
        private static CheckTransition ToBaselineTransition(
            string checkId, CheckResult r, BaselineCheckState wasAt)
        {
            var t = ToTransition(checkId, r);
            t.BaselineTierUnknown = !wasAt.TierRecorded;
            return t;
        }

        /// <summary>
        /// B1: the frozen baseline state of one check — the pass bit AND the tier that produced it.
        /// </summary>
        /// <param name="Verdict">NULL on baselines frozen before the column existed.</param>
        private readonly record struct BaselineCheckState(bool Passed, string? Verdict)
        {
            /// <summary>
            /// True when this baseline row made a real PASS/FAIL assertion about the control.
            ///
            /// A NULL verdict counts as an assertion ON PURPOSE. Those rows predate the column, and
            /// the honest reading of "we never recorded the tier" is UNKNOWN — so they stay on the
            /// pre-existing passed-based basis rather than being retro-labelled either way. That
            /// keeps every historical baseline reading exactly as it did before B1 (no silent
            /// rewriting of a client's recorded history) and confines the new discipline to
            /// baselines frozen with the tier actually recorded. It is the same rule
            /// <see cref="CheckClassification.IsWarnVerdict"/> already states for
            /// <c>check_results.verdict</c>: null is not a WARN.
            /// </summary>
            /// <summary>
            /// A3 (2026-07-20): whether this baseline row records WHICH tier produced its pass
            /// bit. False for every row frozen before the verdict column existed.
            ///
            /// <para><see cref="HasAssertion"/> deliberately treats those rows as assertions so
            /// history is not retro-labelled — but that choice has a cost, and this property is
            /// what lets the UI state the cost instead of hiding it. On an untiered row a frozen
            /// WARN wrote passed=1 and is indistinguishable from a frozen PASS, so a later genuine
            /// FAIL is filed as "Regressed (pass → fail)" — a regression from a state nobody ever
            /// observed.</para>
            /// </summary>
            public bool TierRecorded => Verdict != null;

            public bool HasAssertion =>
                Verdict == null ||
                (!CheckClassification.IsWarnVerdict(Verdict) &&
                 !string.Equals(Verdict, "SKIP", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(Verdict, "INFO", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// B1: the tier to freeze into a baseline row. A non-scorable result records the tier that
        /// made it non-scorable (WARN/SKIP/INFO) — that is the whole point of the column. A
        /// scorable result records the plain assertion it made. Derived through
        /// <see cref="CheckClassification"/> rather than off <c>r.Verdict</c> directly, so a check
        /// that is INFO by declared Severity but carries no Verdict string still freezes as INFO.
        /// </summary>
        private static string BaselineVerdictFor(CheckResult r) =>
            CheckClassification.IsWarn(r) ? "WARN" :
            CheckClassification.IsSkip(r) ? "SKIP" :
            CheckClassification.IsInfo(r) ? "INFO" :
            r.Passed ? "PASS" : "FAIL";

        private HistoryRead<Dictionary<string, BaselineCheckState>> LoadBaselineChecks(long baselineId)
        {
            var map = new Dictionary<string, BaselineCheckState>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT check_id, passed, verdict FROM baseline_check_results WHERE baseline_id = @bid;";
                cmd.Parameters.AddWithValue("@bid", baselineId);
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    map[rdr.GetString(0)] = new BaselineCheckState(
                        Passed: rdr.GetInt32(1) == 1,
                        Verdict: rdr.IsDBNull(2) ? null : rdr.GetString(2));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LoadBaselineChecks failed for baseline {Id}", baselineId);
                return HistoryRead.Failed(new Dictionary<string, BaselineCheckState>(StringComparer.OrdinalIgnoreCase), ex);
            }
            return HistoryRead.Read(map);
        }

        public void Dispose()
        {
            _purgeTimer?.Dispose();
        }
    }

    // ── Models ──────────────────────────────────────────────────────

    public class HealthScoreTrendPoint
    {
        public string RecordedDate { get; set; } = "";
        public int CompositeScore { get; set; }
        public int PerfScore { get; set; }
        public int ComplianceScore { get; set; }
        public int SecurityScore { get; set; }
        public int ResourceScore { get; set; }
        public int BlockingScore { get; set; }
    }

    public class GovernanceTrendPoint
    {
        public string RecordedAt { get; set; } = "";
        public double OverallScore { get; set; }
        public string Band { get; set; } = "";
        public double? SecurityScore { get; set; }
        public double? PerformanceScore { get; set; }
        public double? ReliabilityScore { get; set; }
        public double? ComplianceScore { get; set; }
        public double? CostScore { get; set; }
        public int TotalFindings { get; set; }
        public int PassedFindings { get; set; }
        public int FailedFindings { get; set; }
    }

    public class GovernanceWeeklyAverage
    {
        public string Week { get; set; } = "";
        public double AvgScore { get; set; }
        public double AvgSecurity { get; set; }
        public double AvgPerformance { get; set; }
        public double AvgReliability { get; set; }
        public double AvgCompliance { get; set; }
        public double AvgCost { get; set; }
        public double MinScore { get; set; }
        public double MaxScore { get; set; }
        public int Samples { get; set; }
    }

    public class CheckHistoryPoint
    {
        public string Server { get; set; } = "";
        public string RecordedAt { get; set; } = "";

        /// <summary>"Not a failure" — PASS, SKIP, INFO and WARN all set this true. Classify the point
        /// with <see cref="CheckClassification.IsScorableHistory"/> before treating it as a pass
        /// (ruling #4, 2026-07-20; sweep2-wp2d, C22).</summary>
        public bool Passed { get; set; }

        /// <summary>Ruling #4 (2026-07-20): the raw verdict tier for this point. Null for rows
        /// recorded before check_results.verdict existed — a trend must therefore treat null as
        /// "unknown tier", never as a confirmed PASS.</summary>
        public string? Verdict { get; set; }

        public double? ActualValue { get; set; }
        public string Severity { get; set; } = "";

        /// <summary>check_results.message. Read (sweep2-wp2d, C22) because a permission or
        /// AG-readability SKIP persists verdict NULL and is known only by its "SKIP" message prefix;
        /// without it <see cref="CheckClassification.IsScorableHistory"/> would count that run as a
        /// pass where the rehydrated audit grid does not.</summary>
        public string Message { get; set; } = "";

        /// <summary>check_results.error_message (small-followups-0924, SMALL-D8 = A). NULL IS NOT AN ERROR:
        /// null for a run that did not error and for every row written before the column existed. Passed to
        /// <see cref="CheckClassification.IsScorableHistory"/>, so an errored run is unassessed on the trend
        /// exactly as it is in the rehydrated grid.</summary>
        public string? ErrorMessage { get; set; }

        public string CheckName { get; set; } = "";
        public string Category { get; set; } = "";
    }

    /// <summary>What a baseline read found (GovernanceHistoryService.LookupActiveBaseline).</summary>
    public enum BaselineReadState
    {
        /// <summary>An active baseline was read.</summary>
        Found,
        /// <summary>The read worked and there is no active baseline.</summary>
        None,
        /// <summary>The read failed, so whether a baseline exists is not known.</summary>
        CouldNotRead,
    }

    /// <summary>
    /// A baseline read and its outcome. <see cref="StoreRefused"/> is true when the history store
    /// itself was refused (its cipher key is missing or does not open it), as opposed to any other
    /// read failure.
    /// </summary>
    public sealed record BaselineLookup(BaselineReadState State, BaselineSummary? Baseline, bool StoreRefused)
    {
        public static BaselineLookup None { get; } = new(BaselineReadState.None, null, false);
        public static BaselineLookup Found(BaselineSummary baseline) => new(BaselineReadState.Found, baseline, false);
        public static BaselineLookup CouldNotRead(bool storeRefused) => new(BaselineReadState.CouldNotRead, null, storeRefused);
    }

    /// <summary>What GovernanceHistoryService.FreezeFirstBaselineIfNone did.</summary>
    public enum FirstBaselineFreeze
    {
        /// <summary>A first baseline was frozen.</summary>
        Frozen,
        /// <summary>An active baseline already exists; nothing was written.</summary>
        AlreadyFrozen,
        /// <summary>The baseline read failed; no freeze was attempted.</summary>
        CouldNotRead,
        /// <summary>The read said none, and the freeze itself failed.</summary>
        Failed,
    }

    /// <summary>Summary of a frozen baseline (the "gospel" or a re-baseline milestone).</summary>
    public class BaselineSummary
    {
        public long BaselineId { get; set; }
        public string ServerName { get; set; } = "";
        public string CapturedAt { get; set; } = "";
        public string? Reason { get; set; }
        public int CompositeScore { get; set; }
        public int TotalChecks { get; set; }
        public int PassedChecks { get; set; }
        public int FailedChecks { get; set; }
    }

    /// <summary>One check that changed state between baseline and the current run.</summary>
    public class CheckTransition
    {
        public string CheckId { get; set; } = "";
        public string CheckName { get; set; } = "";
        public string Category { get; set; } = "";
        public string Severity { get; set; } = "";
        public double EffortHours { get; set; }

        /// <summary>B1: the current raw verdict tier, so an Unassessable row can say WHY it became
        /// unassessable (WARN = could not see; SKIP = no longer applicable; INFO = informational).
        /// Null for a plain scorable pass/fail.</summary>
        public string? Verdict { get; set; }

        /// <summary>B1: for <see cref="CheckTransitionResult.Unassessable"/> only — whether the
        /// baseline had this check PASSING. False means it was failing at baseline and the fix can
        /// no longer be confirmed, which is the more urgent of the two.</summary>
        public bool BaselineWasPassing { get; set; }

        /// <summary>
        /// A3 (2026-07-20): for <see cref="CheckTransitionResult.Resolved"/> and
        /// <see cref="CheckTransitionResult.Regressed"/> — the baseline row this was compared
        /// against carries NO verdict tier, because it was frozen before the column existed.
        ///
        /// <para>The comparison is therefore only as good as the raw <c>passed</c> bit, and that
        /// bit cannot tell a PASS from a WARN/SKIP/INFO: all four wrote 1. So a check that was
        /// WARN at baseline and genuinely FAILS now lands here as "pass → fail", alleging a
        /// regression from a state that was never asserted. This flag does not correct the
        /// classification — correcting it would mean rewriting a client's recorded history, which
        /// the ruling forbids. It marks the row so the caveat appears where the number is READ.</para>
        /// </summary>
        public bool BaselineTierUnknown { get; set; }
    }

    /// <summary>
    /// Baseline-vs-current transitions. Resolved (Fail→Pass) and Regressed (Pass→Fail)
    /// are the rock-solid signals; NewlyFailing and DisappearedFailing are reported
    /// separately because they aren't true transitions of a baseline check.
    /// </summary>
    public class CheckTransitionResult
    {
        public string ServerName { get; set; } = "";
        public long BaselineId { get; set; }
        public string BaselineCapturedAt { get; set; } = "";
        public int BaselineCompositeScore { get; set; }
        public int CurrentCompositeScore { get; set; }

        public List<CheckTransition> Resolved { get; set; } = new();          // Fail → Pass
        public List<CheckTransition> Regressed { get; set; } = new();         // Pass → Fail
        public List<CheckTransition> NewlyFailing { get; set; } = new();      // not in baseline, failing now
        public List<CheckTransition> DisappearedFailing { get; set; } = new();// failing at baseline, absent now

        /// <summary>
        /// B1 (2026-07-20): checks the baseline could assess and the current run CANNOT — the
        /// result went to WARN (could not see), SKIP (no longer applicable) or INFO. Neither
        /// Resolved nor Regressed: no assertion was made, so no fix may be claimed and no
        /// regression may be alleged. Kept out of <see cref="Resolved"/> above all, because that
        /// list is summed into the client-facing remediation-hours figure.
        /// </summary>
        public List<CheckTransition> Unassessable { get; set; } = new();

        /// <summary>A3: how many rows the compared baseline holds in total.</summary>
        public int BaselineCheckCount { get; set; }

        /// <summary>
        /// A3 (2026-07-20): how many of those rows were frozen with NO verdict tier — i.e. before
        /// <c>baseline_check_results.verdict</c> existed. Every transition computed against such a
        /// row rests on the raw <c>passed</c> bit alone, which cannot distinguish a PASS from a
        /// WARN/SKIP/INFO. Non-zero means <see cref="Regressed"/> may contain regressions from
        /// states that were never asserted, and <see cref="Resolved"/> may contain fixes to
        /// failures that were never asserted either.
        /// </summary>
        public int UntieredBaselineChecks { get; set; }

        /// <summary>A3: true when ANY compared baseline row predates the verdict column. This is
        /// the condition the UI must caveat — see Pages/BaselineProgress.razor.</summary>
        public bool BaselineIsPreMigration => UntieredBaselineChecks > 0;

        /// <summary>Current composite score minus baseline composite score. Positive = improvement.</summary>
        public int HealthDelta => CurrentCompositeScore - BaselineCompositeScore;
    }

    public class IntegrityViolation
    {
        public long IntegrityId { get; set; }
        public string ReportType { get; set; } = "";
        public long ReportId { get; set; }
        public string ServerName { get; set; } = "";
        public string RecordedAt { get; set; } = "";
        public string ExpectedPrevious { get; set; } = "";
        public string ActualPrevious { get; set; } = "";
        public string Message { get; set; } = "";
    }
}
