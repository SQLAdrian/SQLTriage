/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:AlertHistoryService.Class — persists alert history to a local SQLite database
    /// <summary>
    /// Persists alert history to a local SQLite database (alert-history.db).
    /// Supports insert, update, query by date range, and automatic purge of records older than retention period.
    /// IR-5: includes incident lifecycle columns (state, state_updated_utc, state_updated_by, incident_notes).
    /// </summary>
    public class AlertHistoryService : IDisposable
    {
        private readonly ILogger<AlertHistoryService> _logger;
        private readonly string _connectionString;
        private readonly System.Timers.Timer _purgeTimer;
        private readonly int _retentionDays;
        private readonly AuditLogService? _audit;

        public AlertHistoryService(ILogger<AlertHistoryService> logger, int retentionDays = 365,
            AuditLogService? audit = null)
            : this(logger, retentionDays, audit, null)
        {
        }

        internal AlertHistoryService(ILogger<AlertHistoryService> logger, int retentionDays,
            AuditLogService? audit, string? dbPath)
        {
            _logger = logger;
            _retentionDays = retentionDays;
            _audit = audit;
            var resolvedPath = dbPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "alert-history.db");
            _connectionString = $"Data Source={resolvedPath};Mode=ReadWriteCreate;Cache=Shared";
            InitializeSchema();
            MigrateIncidentColumns();

            // Purge old records once a day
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
                    -- DE-C3: MUST be set before any tables are created (no-op on existing DBs with auto_vacuum=NONE).
                    PRAGMA auto_vacuum=INCREMENTAL;

                    CREATE TABLE IF NOT EXISTS alert_history (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        alert_id        TEXT NOT NULL,
                        alert_name      TEXT NOT NULL,
                        server_name     TEXT NOT NULL,
                        severity        TEXT NOT NULL,
                        value           REAL NOT NULL,
                        -- REAL NOT NULL predates the firing-basis work and stays that way so an
                        -- existing install needs no table rebuild. A fire with NO threshold
                        -- (a trend, a baseline deviation, or an unrecorded condition) stores 0
                        -- here as a COLUMN FILLER and is reconstructed as null from basis_kind on
                        -- the way out; no reader treats this 0 as a measurement. Only
                        -- FixedThreshold and LearnedBaseline fires store a real number.
                        threshold_value REAL NOT NULL,
                        status          TEXT NOT NULL DEFAULT 'Active',
                        hit_count       INTEGER NOT NULL DEFAULT 1,
                        first_triggered TEXT NOT NULL,
                        last_triggered  TEXT NOT NULL,
                        acknowledged_at TEXT,
                        resolved_at     TEXT,
                        message         TEXT NOT NULL DEFAULT ''
                    );

                    CREATE INDEX IF NOT EXISTS idx_alert_history_alert_server
                        ON alert_history (alert_id, server_name);
                    CREATE INDEX IF NOT EXISTS idx_alert_history_status
                        ON alert_history (status);
                    CREATE INDEX IF NOT EXISTS idx_alert_history_last_triggered
                        ON alert_history (last_triggered);
                ";
                cmd.ExecuteNonQuery();

                _logger.LogInformation("Alert history database initialized");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize alert history database");
            }
        }

        // ── IR-5 migration ────────────────────────────────────────────────────────

        /// <summary>
        /// C3 (2026-08-05). The stored threshold is only a measurement when the basis that fired
        /// carried one, and two of the five do: FixedThreshold and LearnedBaseline. Trend,
        /// baseline-deviation and unrecorded fires store 0 as a column filler (the column is REAL
        /// NOT NULL and predates this work), so this hands back null for them rather than a zero
        /// that reads as "the threshold was 0.00". A deviation fire is built by
        /// <c>FiringBasis.Deviation</c>, which leaves Threshold null by construction, so its stored
        /// 0 was never anything but the filler.
        ///
        /// The test names the bases that DO carry a number, not the ones that do not: a sixth basis
        /// added later then reads back as null until someone states that it measures a threshold,
        /// which is the safe direction to be wrong in.
        ///
        /// A row written BEFORE basis_kind existed has an empty basis, and those keep their stored
        /// number: we do not know that no threshold fired, and inventing a null would be the same
        /// error in the other direction.
        /// </summary>
        private static double? ThresholdFromRow(SqliteDataReader reader)
        {
            var stored = reader.GetDouble(reader.GetOrdinal("threshold_value"));
            var basis = BasisKindFromRow(reader);
            return basis is "" or "FixedThreshold" or "LearnedBaseline" ? stored : null;
        }

        /// <summary>Reads basis_kind, empty when the column has not been migrated in yet.</summary>
        private static string BasisKindFromRow(SqliteDataReader reader)
        {
            try
            {
                var ord = reader.GetOrdinal("basis_kind");
                return reader.IsDBNull(ord) ? "" : reader.GetString(ord);
            }
            catch { return ""; }
        }

        /// <summary>
        /// Idempotent migration: adds incident lifecycle columns if they do not yet exist.
        /// SQLite silently ignores ADD COLUMN for an existing column in older versions, but
        /// some builds throw — we catch "duplicate column" to stay idempotent.
        /// </summary>
        private void MigrateIncidentColumns()
        {
            var columns = new[]
            {
                ("state",             "TEXT NOT NULL DEFAULT 'open'"),
                ("state_updated_utc", "TEXT"),
                ("state_updated_by",  "TEXT"),
                ("incident_notes",    "TEXT"),
                // C3 (2026-08-05): which of the four conditions fired. Without it a stored
                // threshold of 0 is ambiguous between "the threshold was zero" and "there was
                // no threshold", and the second is what a trend fire actually means.
                ("basis_kind",        "TEXT NOT NULL DEFAULT ''"),
                // lane alert-restart-refire (2026-10-07): the three delivery facts an episode needs to survive
                // an engine restart without re-sending (INV-RR1). Written ONLY by StampDelivery, read ONLY by
                // GetOpenEpisodes. NULL / 0 on a row written before they existed, which GetOpenEpisodes reads
                // as "not recorded" (never as "already sent").
                ("last_notified_at",  "TEXT"),
                ("notify_withheld",   "INTEGER NOT NULL DEFAULT 0"),
                ("escalated_at",      "TEXT"),
            };

            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                foreach (var (col, def) in columns)
                {
                    try
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = $"ALTER TABLE alert_history ADD COLUMN {col} {def}";
                        cmd.ExecuteNonQuery();
                    }
                    catch (SqliteException ex) when (
                        ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase) ||
                        ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                    {
                        // Column already present — idempotent, continue.
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[IR-5] Incident column migration failed; lifecycle features disabled");
            }
        }

        // ── IR-5: Incident lifecycle ──────────────────────────────────────────────

        /// <summary>Marks an alert as acknowledged (IR-5).</summary>
        public async Task AcknowledgeAsync(long alertId, string user)
            => await SetIncidentStateAsync(alertId, "acknowledged", user, notes: null);

        /// <summary>Marks an alert as root-caused with optional notes (IR-5).</summary>
        public async Task MarkRootCausedAsync(long alertId, string user, string? notes = null)
            => await SetIncidentStateAsync(alertId, "root_caused", user, notes);

        /// <summary>Closes an incident with optional notes (IR-5).</summary>
        public async Task CloseAsync(long alertId, string user, string? notes = null)
            => await SetIncidentStateAsync(alertId, "closed", user, notes);

        private async Task SetIncidentStateAsync(long alertId, string newState, string user, string? notes)
        {
            try
            {
                // Fetch alert name for the audit record before updating.
                string alertName;
                using (var conn = SqliteCipherHelper.OpenEncrypted(_connectionString))
                {
                    using var nameCmd = conn.CreateCommand();
                    nameCmd.CommandText = "SELECT alert_name FROM alert_history WHERE id = @id";
                    nameCmd.Parameters.AddWithValue("@id", alertId);
                    alertName = nameCmd.ExecuteScalar()?.ToString() ?? alertId.ToString();
                }

                using var writeConn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = writeConn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history
                    SET state             = @state,
                        state_updated_utc = @now,
                        state_updated_by  = @user,
                        incident_notes    = COALESCE(@notes, incident_notes)
                    WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", alertId);
                cmd.Parameters.AddWithValue("@state", newState);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("@user", user);
                cmd.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();

                _audit?.LogIncidentStateChanged(alertId, alertName, newState, user, notes);
                _logger.LogInformation("[IR-5] Alert {Id} ({Name}) → {State} by {User}", alertId, alertName, newState, user);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[IR-5] Failed to set incident state for alert {Id}", alertId);
            }
        }

        // ── End IR-5 ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Inserts or updates an alert history record. If an Active/Acknowledged record exists
        /// for the same alertId+server, increments hit count. Otherwise inserts a new row.
        /// Returns the record ID.
        /// </summary>
        public long UpsertAlert(AlertState state)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);

                // Atomic upsert: try UPDATE first, fall back to INSERT if no rows affected.
                // Runs inside a transaction to prevent race conditions.
                using var tx = conn.BeginTransaction();

                using var updateCmd = conn.CreateCommand();
                updateCmd.Transaction = tx;
                // alerts-r1-13: the UPDATE branch used to refresh value/severity/message but NOT
                // threshold_value or basis_kind, so an already-Active alert that re-fired on a
                // DIFFERENT basis (fixed threshold no longer breached, learned fence or trend now
                // firing) kept the first fire's stale threshold and basis on disk. ThresholdFromRow
                // then handed that stale number back as a measurement because the stale basis_kind
                // said it was one. Same column-filler convention as INSERT: a fire with no threshold
                // stores 0 and is reconstructed as null from basis_kind on the way out.
                updateCmd.CommandText = @"
                    UPDATE alert_history SET
                        hit_count = hit_count + 1,
                        value = @value,
                        last_triggered = @lastTriggered,
                        severity = @severity,
                        message = @message,
                        threshold_value = @threshold,
                        basis_kind = @basisKind
                    WHERE alert_id = @alertId AND server_name = @server
                      AND status IN ('Active', 'Acknowledged')";
                updateCmd.Parameters.AddWithValue("@alertId", state.AlertId);
                updateCmd.Parameters.AddWithValue("@server", state.ServerName);
                updateCmd.Parameters.AddWithValue("@value", state.LastValue);
                updateCmd.Parameters.AddWithValue("@lastTriggered", state.LastTriggered.ToString("o"));
                updateCmd.Parameters.AddWithValue("@severity", state.Severity);
                updateCmd.Parameters.AddWithValue("@message", state.Message);
                updateCmd.Parameters.AddWithValue("@threshold", state.ThresholdValue ?? 0d);
                updateCmd.Parameters.AddWithValue("@basisKind", state.BasisKind ?? "");

                var rowsUpdated = updateCmd.ExecuteNonQuery();
                if (rowsUpdated > 0)
                {
                    // Return the ID of the updated row
                    using var idCmd = conn.CreateCommand();
                    idCmd.Transaction = tx;
                    idCmd.CommandText = @"
                        SELECT id FROM alert_history
                        WHERE alert_id = @alertId AND server_name = @server
                          AND status IN ('Active', 'Acknowledged')
                        ORDER BY last_triggered DESC LIMIT 1";
                    idCmd.Parameters.AddWithValue("@alertId", state.AlertId);
                    idCmd.Parameters.AddWithValue("@server", state.ServerName);
                    var id = (long)idCmd.ExecuteScalar()!;
                    tx.Commit();
                    return id;
                }

                // No existing active record — insert new
                using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = tx;
                insertCmd.CommandText = @"
                    INSERT INTO alert_history
                        (alert_id, alert_name, server_name, severity, value, threshold_value,
                         basis_kind, status, hit_count, first_triggered, last_triggered, message)
                    VALUES
                        (@alertId, @alertName, @server, @severity, @value, @threshold,
                         @basisKind, @status, 1, @first, @last, @message);
                    SELECT last_insert_rowid();";
                insertCmd.Parameters.AddWithValue("@alertId", state.AlertId);
                insertCmd.Parameters.AddWithValue("@alertName", state.AlertName);
                insertCmd.Parameters.AddWithValue("@server", state.ServerName);
                insertCmd.Parameters.AddWithValue("@severity", state.Severity);
                insertCmd.Parameters.AddWithValue("@value", state.LastValue);
                // Column filler only: threshold_value is REAL NOT NULL and a fire with no
                // threshold has none to store — a trend, a baseline deviation, or an unrecorded
                // condition. basis_kind beside it is what makes the 0 readable, and
                // ThresholdFromRow reconstructs the null from it on the way out.
                insertCmd.Parameters.AddWithValue("@threshold", state.ThresholdValue ?? 0d);
                insertCmd.Parameters.AddWithValue("@basisKind", state.BasisKind ?? "");
                insertCmd.Parameters.AddWithValue("@status", state.Status.ToString());
                insertCmd.Parameters.AddWithValue("@first", state.FirstTriggered.ToString("o"));
                insertCmd.Parameters.AddWithValue("@last", state.LastTriggered.ToString("o"));
                insertCmd.Parameters.AddWithValue("@message", state.Message);
                var newId = (long)insertCmd.ExecuteScalar()!;
                tx.Commit();
                return newId;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upsert alert history for {AlertId} on {Server}",
                    state.AlertId, state.ServerName);
                return -1;
            }
        }

        public void ResolveAlert(string alertId, string serverName)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET status = 'Resolved', resolved_at = @now
                    WHERE alert_id = @alertId AND server_name = @server
                      AND status IN ('Active', 'Acknowledged')";
                cmd.Parameters.AddWithValue("@alertId", alertId);
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to resolve alert {AlertId} on {Server}", alertId, serverName);
            }
        }

        /// <summary>
        /// lane alert-restart-refire (INV-RR1, 2026-10-07). Records on the OPEN row of one (alert, server) the
        /// delivery facts the evaluator keeps in memory, so a restarted engine can continue the episode instead of
        /// re-sending it: when it last made a notify decision (sent or withheld), whether that decision withheld,
        /// and when the episode escalated. Writes ONLY the facts passed non-null (COALESCE), never touches
        /// hit_count, status or any other column, and like <see cref="UpsertAlert"/> and <see cref="ResolveAlert"/>
        /// has no LIMIT on its UPDATE. Catches and logs like <see cref="UpsertAlert"/>: a failed stamp must never
        /// throw into the evaluation loop (the cost of a lost stamp is at most one early re-notify after a
        /// restart). The evaluator reaches it ONLY through its dry-run-guarded wrapper HistoryStampDelivery
        /// (INV-R11a; census HistoryWriteCensusTests).
        /// </summary>
        public void StampDelivery(string alertId, string serverName, DateTime? lastNotifiedUtc, bool? notifyWithheld,
            DateTime? escalatedAtUtc)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET
                        last_notified_at = COALESCE(@lastNotified, last_notified_at),
                        notify_withheld  = COALESCE(@withheld, notify_withheld),
                        escalated_at     = COALESCE(@escalatedAt, escalated_at)
                    WHERE alert_id = @alertId AND server_name = @server
                      AND status IN ('Active', 'Acknowledged')";
                cmd.Parameters.AddWithValue("@alertId", alertId);
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@lastNotified",
                    lastNotifiedUtc.HasValue ? (object)lastNotifiedUtc.Value.ToUniversalTime().ToString("o") : DBNull.Value);
                cmd.Parameters.AddWithValue("@withheld",
                    notifyWithheld.HasValue ? (object)(notifyWithheld.Value ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue("@escalatedAt",
                    escalatedAtUtc.HasValue ? (object)escalatedAtUtc.Value.ToUniversalTime().ToString("o") : DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stamp alert delivery for {AlertId} on {Server}", alertId, serverName);
            }
        }

        /// <summary>One open episode as <see cref="GetOpenEpisodes"/> reads it. Every time is UTC
        /// (<see cref="DateTimeKind.Utc"/>). The three delivery facts are null / false on a row written before
        /// StampDelivery existed.</summary>
        public sealed record OpenEpisode(
            long Id, string AlertId, string AlertName, string ServerName, string Severity, string Status,
            double Value, double? ThresholdValue, string BasisKind, int HitCount,
            DateTime FirstTriggeredUtc, DateTime LastTriggeredUtc, DateTime? AcknowledgedAtUtc, string Message,
            DateTime? LastNotifiedUtc, bool NotifyWithheld, DateTime? EscalatedAtUtc);

        /// <summary>
        /// lane alert-restart-refire (2026-10-07). Every OPEN episode (status Active or Acknowledged), ONE per
        /// (alert_id, server_name): the newest open row, MAX(id), when a store holds more than one (UpsertAlert's
        /// UPDATE has no LIMIT, so it keeps them in step). Uncapped and without the DE-C4 warning: it runs once per
        /// engine start, and a capped read would silently leave the 1,001st episode to re-send.
        ///
        /// <para><b>Every time is parsed as UTC</b> (<see cref="DateTimeStyles.RoundtripKind"/> then
        /// ToUniversalTime). Never through <see cref="QueryRecords"/>' mapper: its <c>DateTime.Parse</c> turns an
        /// "o" string ending in Z into LOCAL time, 13 h off UTC in NZDT, which would corrupt FirstTriggered and so
        /// every time-based escalation of a reloaded episode. Pinned by AlertRestartRefireTests.RehydratedTimesAreUtc.</para>
        ///
        /// <para><b>Throws on a store it cannot read.</b> Unlike the other readers it does not swallow: the one
        /// caller, AlertEvaluationService.RehydrateOpenEpisodes, logs one Warning and carries on as before this
        /// lane existed (fail toward sending), which it can only do if it is told the read failed.</para>
        /// </summary>
        public List<OpenEpisode> GetOpenEpisodes()
        {
            var episodes = new List<OpenEpisode>();
            using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT * FROM alert_history
                WHERE id IN (SELECT MAX(id) FROM alert_history
                             WHERE status IN ('Active', 'Acknowledged')
                             GROUP BY alert_id, server_name)";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                episodes.Add(new OpenEpisode(
                    Id: reader.GetInt64(reader.GetOrdinal("id")),
                    AlertId: reader.GetString(reader.GetOrdinal("alert_id")),
                    AlertName: reader.GetString(reader.GetOrdinal("alert_name")),
                    ServerName: reader.GetString(reader.GetOrdinal("server_name")),
                    Severity: reader.GetString(reader.GetOrdinal("severity")),
                    Status: reader.GetString(reader.GetOrdinal("status")),
                    Value: reader.GetDouble(reader.GetOrdinal("value")),
                    ThresholdValue: ThresholdFromRow(reader),
                    BasisKind: BasisKindFromRow(reader),
                    HitCount: reader.GetInt32(reader.GetOrdinal("hit_count")),
                    FirstTriggeredUtc: UtcFromRow(reader, "first_triggered") ?? DateTime.UtcNow,
                    LastTriggeredUtc: UtcFromRow(reader, "last_triggered") ?? DateTime.UtcNow,
                    AcknowledgedAtUtc: UtcFromRow(reader, "acknowledged_at"),
                    Message: reader.GetString(reader.GetOrdinal("message")),
                    LastNotifiedUtc: UtcFromRow(reader, "last_notified_at"),
                    NotifyWithheld: WithheldFromRow(reader),
                    EscalatedAtUtc: UtcFromRow(reader, "escalated_at")));
            }
            return episodes;
        }

        /// <summary>A stored "o" time as UTC, or null when the column is NULL or absent (not yet migrated).</summary>
        private static DateTime? UtcFromRow(SqliteDataReader reader, string column)
        {
            int ord;
            try { ord = reader.GetOrdinal(column); }
            catch (Exception) { return null; }   // column not migrated in yet (GetOrdinal throws)
            if (reader.IsDBNull(ord)) return null;
            return DateTime.Parse(reader.GetString(ord), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                .ToUniversalTime();
        }

        /// <summary>notify_withheld, false when NULL or not yet migrated.</summary>
        private static bool WithheldFromRow(SqliteDataReader reader)
        {
            int ord;
            try { ord = reader.GetOrdinal("notify_withheld"); }
            catch (Exception) { return false; }
            return !reader.IsDBNull(ord) && reader.GetInt64(ord) != 0;
        }

        public void AcknowledgeAlert(string alertId, string serverName)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET status = 'Acknowledged', acknowledged_at = @now
                    WHERE alert_id = @alertId AND server_name = @server
                      AND status = 'Active'";
                cmd.Parameters.AddWithValue("@alertId", alertId);
                cmd.Parameters.AddWithValue("@server", serverName);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to acknowledge alert {AlertId} on {Server}", alertId, serverName);
            }
        }

        /// <summary>
        /// Acknowledges one active alert by its history row id. Returns true when a row moved from
        /// Active to Acknowledged, false when no active row carries that id (already acknowledged,
        /// resolved, or never existed). The REST <c>/alerts/{id}/acknowledge</c> endpoint uses this
        /// so its response reflects what actually happened rather than a blanket success (r2-06).
        /// </summary>
        public bool AcknowledgeById(long id)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET status = 'Acknowledged', acknowledged_at = @now
                    WHERE id = @id AND status = 'Active'";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                return cmd.ExecuteNonQuery() > 0;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to acknowledge alert id {Id}", id);
                return false;
            }
        }

        /// <summary>Acknowledges every Active alert. Returns the number of rows moved to Acknowledged.</summary>
        public int AcknowledgeAll()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET status = 'Acknowledged', acknowledged_at = @now
                    WHERE status = 'Active'";
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to acknowledge all alerts");
                return 0;
            }
        }

        /// <summary>
        /// Auto-acknowledge alerts that have been active longer than the specified hours.
        /// </summary>
        public int AutoAcknowledge(int hoursThreshold)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE alert_history SET status = 'Acknowledged', acknowledged_at = @now
                    WHERE status = 'Active'
                      AND first_triggered < @cutoff";
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddHours(-hoursThreshold).ToString("o"));
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to auto-acknowledge alerts");
                return 0;
            }
        }

        /// <summary>
        /// DE-C4: Returns active/acknowledged alerts up to <paramref name="maxRows"/> rows (default 1 000).
        /// Use <see cref="GetAllActiveAlerts"/> for export scenarios that require every row.
        /// </summary>
        public HistoryRead<List<AlertHistoryRecord>> GetActiveAlerts(int maxRows = 1000)
        {
            // K14: one row past the cap is asked for, so a cut list is told from a full one (CappedRows).
            return QueryRecords(
                "WHERE status IN ('Active', 'Acknowledged') ORDER BY last_triggered DESC LIMIT @maxRows",
                maxRows,
                new[] { ("@maxRows", CappedRows.OnePast(maxRows).ToString(CultureInfo.InvariantCulture)) });
        }

        /// <summary>
        /// DE-C4: Returns ALL active/acknowledged alerts without a row limit. Use only for
        /// export or reporting — materialises the full result set. Logs a Warning on use
        /// to make unbounded reads visible in observability tooling.
        /// </summary>
        public HistoryRead<List<AlertHistoryRecord>> GetAllActiveAlerts()
        {
            _logger.LogWarning(
                "[DE-C4] GetAllActiveAlerts called — unbounded query; ensure this is intentional (export/report path only)");
            return QueryRecords("WHERE status IN ('Active', 'Acknowledged') ORDER BY last_triggered DESC");
        }

        public HistoryRead<List<AlertHistoryRecord>> GetRecentHistory(int maxRecords = 100)
        {
            return QueryRecords("ORDER BY last_triggered DESC LIMIT @maxRecords",
                maxRecords,
                new[] { ("@maxRecords", CappedRows.OnePast(maxRecords).ToString(CultureInfo.InvariantCulture)) });
        }

        public HistoryRead<List<AlertHistoryRecord>> GetHistoryByDateRange(DateTime from, DateTime to)
        {
            return QueryRecords(
                "WHERE last_triggered BETWEEN @from AND @to ORDER BY last_triggered DESC",
                ("@from", from.ToString("o")),
                ("@to", to.ToString("o")));
        }

        public HistoryRead<List<AlertHistoryRecord>> GetHistoryByAlert(string alertId, int maxRecords = 50)
        {
            return QueryRecords(
                "WHERE alert_id = @alertId ORDER BY last_triggered DESC LIMIT @maxRecords",
                maxRecords,
                new[]
                {
                    ("@alertId", alertId),
                    ("@maxRecords", CappedRows.OnePast(maxRecords).ToString(CultureInfo.InvariantCulture)),
                });
        }

        public HistoryRead<int> GetActiveCount()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM alert_history WHERE status = 'Active'";
                return HistoryRead.Read(Convert.ToInt32(cmd.ExecuteScalar()));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query active alert count from history database");
                return HistoryRead.Failed(0, ex);
            }
        }

        private HistoryRead<List<AlertHistoryRecord>> QueryRecords(string whereClause, params (string name, string value)[] parameters)
            => QueryRecords(whereClause, 0, parameters);

        /// <summary>
        /// K14 (capped-history-read-silent): a read with <paramref name="cap"/> above 0 is a CAPPED read, newest first.
        /// Its caller binds the LIMIT to <see cref="CappedRows.OnePast"/>, and the list handed back is a
        /// <see cref="CappedRows{T}"/> that drops the extra row and says the cap was hit
        /// (<see cref="CappedRows.NoteOf"/>; Pages/Alerts.razor LoadHistory shows it). Guard: A2Tail2SiteTests.
        /// </summary>
        private HistoryRead<List<AlertHistoryRecord>> QueryRecords(string whereClause, int cap, (string name, string value)[] parameters)
        {
            List<AlertHistoryRecord> records = cap > 0 ? new CappedRows<AlertHistoryRecord>(cap) : new List<AlertHistoryRecord>();
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT * FROM alert_history {whereClause}";
                foreach (var (name, value) in parameters)
                    cmd.Parameters.AddWithValue(name, value);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = new AlertHistoryRecord
                    {
                        Id = reader.GetInt64(reader.GetOrdinal("id")),
                        AlertId = reader.GetString(reader.GetOrdinal("alert_id")),
                        AlertName = reader.GetString(reader.GetOrdinal("alert_name")),
                        ServerName = reader.GetString(reader.GetOrdinal("server_name")),
                        Severity = reader.GetString(reader.GetOrdinal("severity")),
                        Value = reader.GetDouble(reader.GetOrdinal("value")),
                        ThresholdValue = ThresholdFromRow(reader),
                        BasisKind = BasisKindFromRow(reader),
                        Status = reader.GetString(reader.GetOrdinal("status")),
                        HitCount = reader.GetInt32(reader.GetOrdinal("hit_count")),
                        FirstTriggered = DateTime.Parse(reader.GetString(reader.GetOrdinal("first_triggered"))),
                        LastTriggered = DateTime.Parse(reader.GetString(reader.GetOrdinal("last_triggered"))),
                        AcknowledgedAt = reader.IsDBNull(reader.GetOrdinal("acknowledged_at"))
                            ? null : DateTime.Parse(reader.GetString(reader.GetOrdinal("acknowledged_at"))),
                        ResolvedAt = reader.IsDBNull(reader.GetOrdinal("resolved_at"))
                            ? null : DateTime.Parse(reader.GetString(reader.GetOrdinal("resolved_at"))),
                        Message = reader.GetString(reader.GetOrdinal("message"))
                    };
                    // IR-5: read lifecycle columns if present (added by migration).
                    try
                    {
                        var stateOrd = reader.GetOrdinal("state");
                        rec.IncidentState = reader.IsDBNull(stateOrd) ? "open" : reader.GetString(stateOrd);
                        var suOrd = reader.GetOrdinal("state_updated_utc");
                        rec.IncidentStateUpdatedAt = reader.IsDBNull(suOrd)
                            ? null : DateTime.Parse(reader.GetString(suOrd));
                        var subOrd = reader.GetOrdinal("state_updated_by");
                        rec.IncidentStateUpdatedBy = reader.IsDBNull(subOrd) ? null : reader.GetString(subOrd);
                        var notesOrd = reader.GetOrdinal("incident_notes");
                        rec.IncidentNotes = reader.IsDBNull(notesOrd) ? null : reader.GetString(notesOrd);
                    }
                    catch { /* columns not yet migrated — leave defaults */ }
                    records.Add(rec);
                }
                CappedRows.TrimToCap(records);
                return HistoryRead.Read(records);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to query alert history");
                return HistoryRead.Failed(records, ex);
            }
        }

        /// <summary>
        /// Enforces retention based on the current global default (called each evaluation cycle).
        /// Only purges if the provided retentionDays differs from the configured default.
        /// </summary>
        public void EnforceRetention(int retentionDays)
        {
            if (retentionDays == _retentionDays) return; // no change, daily timer handles it
            PurgeOldRecords(retentionDays);
        }

        private void PurgeOldRecords() => PurgeOldRecords(_retentionDays);

        private void PurgeOldRecords(int retentionDays)
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    DELETE FROM alert_history
                    WHERE last_triggered < @cutoff AND status = 'Resolved'";
                cmd.Parameters.AddWithValue("@cutoff", DateTime.UtcNow.AddDays(-retentionDays).ToString("o"));
                var deleted = cmd.ExecuteNonQuery();
                if (deleted > 0)
                    _logger.LogInformation("Purged {Count} resolved alert history records older than {Days} days",
                        deleted, retentionDays);
                // DE-C3: reclaim space after purge, through the one helper (INV-H1; census
                // GovernanceHistoryPurgeVacuumCensusTests).
                SqliteIncrementalVacuum.Run(conn);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to purge old alert history records");
            }
        }

        public void Dispose()
        {
            _purgeTimer?.Stop();
            _purgeTimer?.Dispose();
        }
    }

#nullable enable
    /// <summary>What a capped list says about its cap (K14): see <see cref="CappedRows"/>.</summary>
    public interface ICappedRows
    {
        /// <summary>The cap the read ran under.</summary>
        int Cap { get; }

        /// <summary>True when the store held more rows than <see cref="Cap"/>: older rows were left unread.</summary>
        bool CapHit { get; }

        /// <summary>The sentence a caller shows when the cap was hit, else null.</summary>
        string? CapNote { get; }
    }

    /// <summary>
    /// The rows of a CAPPED, newest-first history read (K14, ruling W2R2, lane antigravity-waves-1-7-land). It IS a
    /// <c>List&lt;T&gt;</c>, so every caller keeps working; a caller that shows the rows shows
    /// <see cref="CappedRows.NoteOf"/> beside them. The reader asks the store for ONE row past the cap
    /// (<see cref="CappedRows.OnePast"/>), fills this list newest first and calls <see cref="CappedRows.TrimToCap{T}"/>:
    /// the notice is raised only when a row really was left out, never when the store held exactly the cap.
    /// </summary>
    public sealed class CappedRows<T> : List<T>, ICappedRows
    {
        /// <summary>For <c>HistoryRead.Failed</c>, which rebuilds a failed read's list by its parameterless constructor.</summary>
        public CappedRows() { }

        public CappedRows(int cap) { Cap = cap; }

        public int Cap { get; }

        public bool CapHit { get; private set; }

        public string? CapNote => CappedRows.NoteFor(CapHit, Cap);

        /// <summary>Drops what lies past the cap (the oldest rows of a newest-first read) and records the cut.</summary>
        internal void Trim()
        {
            if (Cap <= 0 || Count <= Cap) return;
            RemoveRange(Cap, Count - Cap);
            CapHit = true;
        }
    }

    /// <summary>
    /// INVARIANT (K14, meta defect class capped-history-read-silent): <b>a capped history read never hides rows
    /// silently.</b> The ONE shared thing the capped SQLite history reads use (AlertHistoryService,
    /// ScheduledTaskHistoryService, BlockingHistoryService): <see cref="OnePast"/> is the LIMIT the reader binds,
    /// <see cref="TrimToCap{T}"/> / <see cref="TrimToCap(System.Data.DataTable, int)"/> cut the extra row and record the
    /// cut, and <see cref="NoteOf"/> is the sentence a caller shows. Census: CappedHistoryReadCensusTests (each capped
    /// read's Notice row names <c>CappedRows.TrimToCap</c>, which its file calls). Guard: A2Tail2SiteTests.
    /// </summary>
    public static class CappedRows
    {
        /// <summary>The notice's wording; {0} is the cap.</summary>
        public const string CapNoteFormat = "Showing the newest {0:N0} rows. Older rows were not read.";

        /// <summary>Where a capped <see cref="System.Data.DataTable"/> carries its notice (ExtendedProperties).</summary>
        public const string DataTableNoteKey = "SQLTriage.CapNote";

        /// <summary>The LIMIT a capped read binds: one row past the cap, which is how a cut read is told from a full
        /// one. A cap of 0 or less (no cap in SQLite) and int.MaxValue are passed through unchanged.</summary>
        public static int OnePast(int cap) => cap <= 0 || cap == int.MaxValue ? cap : cap + 1;

        /// <summary>For a list a capped reader filled newest first with up to one row past its cap: drops the extra
        /// row and records that the cap was hit. A plain list (an uncapped read) is left as it is.</summary>
        public static void TrimToCap<T>(List<T>? rows) => (rows as CappedRows<T>)?.Trim();

        /// <summary>The same for a table filled newest first: rows past <paramref name="cap"/> are removed and the
        /// notice is stored on the table (<see cref="DataTableNoteKey"/>).</summary>
        public static void TrimToCap(System.Data.DataTable? table, int cap)
        {
            if (table == null || cap <= 0 || table.Rows.Count <= cap) return;
            for (var i = table.Rows.Count - 1; i >= cap; i--) table.Rows.RemoveAt(i);
            table.ExtendedProperties[DataTableNoteKey] = NoteFor(true, cap);
        }

        /// <summary>The cap notice of rows a capped read returned, or null when the cap was not hit (or the rows did
        /// not come from a capped read).</summary>
        public static string? NoteOf(object? rows) => rows switch
        {
            ICappedRows capped => capped.CapNote,
            System.Data.DataTable table => table.ExtendedProperties[DataTableNoteKey] as string,
            _ => null,
        };

        internal static string? NoteFor(bool capHit, int cap) =>
            capHit ? string.Format(System.Globalization.CultureInfo.CurrentCulture, CapNoteFormat, cap) : null;
    }
#nullable restore
}
