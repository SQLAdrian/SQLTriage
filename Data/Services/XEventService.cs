/* In the name of God, the Merciful, the Compassionate */

using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services;

// BM:XEventService.Class — manages Extended Events sessions and monitoring
/// <summary>
/// Service for managing Extended Events sessions and monitoring
/// </summary>
public class XEventService
{
    private readonly ILogger<XEventService> _logger;
    private readonly ServerConnectionManager _connectionManager;

    // Ruling R1 (2026-09-01): the five lifecycle statements below are app-issued DDL against a
    // monitored server, so each writes the tamper-evident audit chain AND a Change Ledger row.
    // Before this lane they journaled nothing at all — an operator could create, start and drop an
    // event session on a client's instance and no register in the product held a record of it.
    // Nullable because a host may not register the journal; every call site is null-conditional, so
    // the absence degrades the record rather than the operation.
    private readonly DdlJournal? _journal;

    // Invariant I3 (lane server-capture-nopants-gate): a capture the product starts is recorded so the shell can
    // say it "may cause unexpected overhead"; stop and drop remove it; every successful read of a server's running
    // sessions reconciles it. Nullable for the same reason as the journal. Tests: CaptureOverheadNoticeTests.
    private readonly CaptureOverheadRegistry? _captures;

    /// <summary>The audit/ledger surface id shared by all five lifecycle statements.</summary>
    private const string Surface = AuditLogService.DdlSurfaces.XEventLifecycle;

    public XEventService(ILogger<XEventService> logger, ServerConnectionManager connectionManager,
        DdlJournal? journal = null, CaptureOverheadRegistry? captures = null)
    {
        _logger = logger;
        _connectionManager = connectionManager;
        _journal = journal;
        _captures = captures;
    }

    /// <summary>
    /// The instance name to journal against, read from the connection string WITHOUT opening a
    /// connection — the attempt has to be on disk before the connection is opened, and a failure
    /// to connect is itself an outcome worth recording against a named server. Returns
    /// "unknown-server" rather than throwing: a malformed connection string must not be the reason
    /// a DDL attempt goes unjournaled.
    /// </summary>
    private static string ServerFor(string connectionString)
    {
        try
        {
            var ds = new SqlConnectionStringBuilder(connectionString).DataSource;
            return string.IsNullOrWhiteSpace(ds) ? "unknown-server" : ds;
        }
        catch
        {
            return "unknown-server";
        }
    }

    /// <summary>
    /// Journals a terminal state for one lifecycle statement. Wrapped so all five paths record
    /// through one line each, and so the failure path cannot be the one that forgets: a failed DDL
    /// is journaled as failed, never as absent.
    /// </summary>
    private Task RecordOutcomeAsync(string operation, string server, string sql, string outcome,
        string? errorMessage = null)
        => _journal?.RecordOutcomeAsync(Surface, operation, server, sql, outcome, errorMessage)
           ?? Task.CompletedTask;

    /// <summary>
    /// Get all XEvent sessions on the server
    /// </summary>
    public async Task<XeSessionList<XEventSession>> GetSessionsAsync(string connectionString, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var sessions = new XeSessionList<XEventSession>();

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);

            // DR-1 (lane server-capture-nopants-gate, 2026-10-09): this query used to select is_enabled, wait_type,
            // wait_time, drop_event_time, total_runtime, total_events_emitted and total_buffer_size_bytes from
            // sys.dm_xe_sessions. None of them exists (Msg 207 on 2016-2022, proved read-only on NEW2022 and OLD2017,
            // evidence/server-capture-nopants-gate-2026-10-09/builder/live/), and the catch below hid it, so the page
            // never listed a session. Now: every DEFINED session, running or not, with the real columns. No DMV column
            // holds an emitted-event count or a wait, so those keep their shape and read 0 / NULL.
            // Critic B3-C1 (2026-11-05): without VIEW SERVER STATE, sys.server_event_sessions returns 0 rows and no
            // error, so the first result set is the VIEW SERVER STATE bit from the same batch (EngineEdition 5 counts
            // as held). The page claims "no sessions" only with the bit (CleanClaimKind.XeSessionsNone).
            var sql = ViewServerStateSql + @"
                SELECT
                    ses.name                                                        AS SessionName,
                    dm.create_time                                                  AS CreateTime,
                    CAST(CASE WHEN dm.name IS NOT NULL THEN 1 ELSE 0 END AS bit)    AS IsEnabled,
                    CAST(NULL AS nvarchar(60))                                      AS WaitType,
                    CAST(0 AS bigint)                                               AS WaitTime,
                    CAST(NULL AS datetime)                                          AS DropEventTime,
                    CAST(0 AS float)                                                AS TotalRuntime,
                    CAST(0 AS bigint)                                               AS TotalEventsEmitted,
                    CAST(ISNULL(dm.total_buffer_size, 0) AS bigint)                 AS BufferSizeBytes
                FROM sys.server_event_sessions ses
                LEFT JOIN sys.dm_xe_sessions dm ON dm.name = ses.name
                ORDER BY ses.name";

            using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, connection);
            cmd.CommandTimeout = 30;

            using var reader = await cmd.ExecuteReaderAsync(ct);
            ct.ThrowIfCancellationRequested();
            sessions.ViewServerStateHeld = await ReadViewServerStateAsync(reader);
            ct.ThrowIfCancellationRequested();
            while (await reader.ReadAsync(ct))
            {
                sessions.Add(new XEventSession
                {
                    Name = reader.GetString(0),
                    CreateTime = reader.IsDBNull(1) ? DateTime.MinValue : reader.GetDateTime(1),
                    IsEnabled = reader.GetBoolean(2),
                    WaitType = reader.IsDBNull(3) ? null : reader.GetString(3),
                    WaitTime = reader.GetInt64(4),
                    DropEventTime = reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                    TotalRuntimeMs = reader.GetDouble(6),
                    TotalEventsEmitted = reader.GetInt64(7),
                    BufferSizeBytes = reader.GetInt64(8)
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // K5 (W2-08): a cancel that arrives as a SqlException or a closed reader is still the cancel. Callers of this
        // read catch OperationCanceledException, so a cancel under OUR token keeps that type.
        catch (Exception cex) when (CancellationClassifier.IsCancelled(cex, ct))
        {
            CancellationClassifier.LogCoincident(_logger, cex);
            if (cex is OperationCanceledException || !ct.IsCancellationRequested) throw;
            throw new OperationCanceledException("Extended Events session read cancelled", cex, ct);
        }
        catch (Exception ex)
        {
            throw ReadFailed(connectionString, ex);
        }
        _captures?.Reconcile(ServerFor(connectionString), sessions.Where(s => s.IsEnabled).Select(s => s.Name));
        return sessions;
    }

    /// <summary>
    /// Get events from a specific session
    /// </summary>
    public async Task<List<XEventEvent>> GetSessionEventsAsync(string connectionString, string sessionName)
    {
        var events = new List<XEventEvent>();

        if (string.IsNullOrWhiteSpace(sessionName))
        {
            _logger.LogWarning("GetSessionEventsAsync called with empty sessionName");
            return events;
        }

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            // Use parameterized query to prevent SQL injection
            var sql = @"
                SELECT 
                    e.name AS EventName,
                    e.description AS Description,
                    e.package_name AS PackageName
                FROM sys.dm_xe_session_events e
                WHERE e.session_name = @SessionName
                ORDER BY e.name";

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            cmd.Parameters.Add(new SqlParameter("@SessionName", sessionName));

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                events.Add(new XEventEvent
                {
                    Name = reader.GetString(0),
                    Description = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    PackageName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting XEvent session events for {SessionName}", sessionName);
        }

        return events;
    }

    /// <summary>
    /// Get available event packages
    /// </summary>
    public async Task<List<XEventPackage>> GetPackagesAsync(string connectionString)
    {
        var packages = new List<XEventPackage>();

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            var sql = @"
                SELECT 
                    p.name AS PackageName,
                    p.description AS Description,
                    p.capabilities AS Capabilities
                FROM sys.dm_xe_packages p
                WHERE p.name NOT LIKE 'Microsoft%'
                ORDER BY p.name";

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                packages.Add(new XEventPackage
                {
                    Name = reader.GetString(0),
                    Description = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    Capabilities = reader.IsDBNull(2) ? 0 : reader.GetInt32(2)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting XEvent packages");
        }

        return packages;
    }

    /// <summary>
    /// Get available events in a package
    /// </summary>
    public async Task<List<XEventInfo>> GetEventsInPackageAsync(string connectionString, string packageName)
    {
        var events = new List<XEventInfo>();

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            var sql = $@"
                SELECT 
                    o.name AS EventName,
                    o.description AS Description
                FROM sys.dm_xe_objects o
                WHERE o.object_type = 'event'
                AND o.name NOT LIKE '%_completed'
                AND o.name NOT LIKE '%_batch'
                AND o.package = '{packageName.Replace("'", "''")}'
                ORDER BY o.name";

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                events.Add(new XEventInfo
                {
                    Name = reader.GetString(0),
                    Description = reader.IsDBNull(1) ? string.Empty : reader.GetString(1)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting events in package {PackageName}", packageName);
        }

        return events;
    }

    // ── Identifier / literal escaping (the one place session names are made safe) ──────
    //
    // A session name is an IDENTIFIER, and T-SQL has no parameter form for one, so every
    // lifecycle statement in this file interpolates the name as text. Until 2026-09-01 four of
    // the five did it raw. XEvents.razor passes NewSessionName, a free-text box the operator
    // types, so a name carrying a ']' closed its own brackets and the rest of the name became
    // T-SQL. PROVED live on MSI\NEW2022 on 2026-08-25 by typing a name containing ']': one
    // CreateSessionAsync call emitted a three-statement batch and created TWO event sessions.
    //
    // The two helpers below are the chokepoint. Every lifecycle statement routes its name
    // through BracketQuote (identifier position) or QuoteLiteral (inside a string literal), so
    // there is one escaping rule and one place to read it. Escaping, not validation: a DBA may
    // legitimately name a session anything sys.server_event_sessions accepts, and a whitelist
    // would reject working names while still needing this code for the names it allows.

    /// <summary>
    /// QUOTENAME-equivalent bracket quoting for a T-SQL identifier: every interior <c>]</c> is
    /// doubled, then the whole name is wrapped in brackets. The result is always exactly one
    /// identifier, so no name — however hostile — can close the brackets early and append a
    /// statement. Null or empty yields <c>[]</c>, which SQL Server rejects as an invalid name;
    /// that is the honest outcome for a blank session name and never a silent no-op.
    /// </summary>
    internal static string BracketQuote(string? identifier) =>
        "[" + (identifier ?? string.Empty).Replace("]", "]]") + "]";

    /// <summary>
    /// Escapes a value for use INSIDE a T-SQL single-quoted string literal by doubling every
    /// interior <c>'</c>. Used for the .xel filename, which carries the session name as literal
    /// text rather than as an identifier — a different quoting context, and a <c>]</c> is
    /// harmless there while a <c>'</c> is not. The caller supplies the surrounding quotes.
    /// </summary>
    internal static string QuoteLiteral(string? value) =>
        (value ?? string.Empty).Replace("'", "''");

    /// <summary>
    /// Builds the CREATE EVENT SESSION statement issued by <see cref="CreateSessionAsync"/>.
    ///
    /// ⚠ THE PREDICATE BELONGS INSIDE THE EVENT'S OWN PARENTHESES. T-SQL accepts
    /// <c>ADD EVENT sqlserver.error_reported(WHERE severity &gt;= 17)</c> and rejects a bare
    /// <c>WHERE</c> line placed between ADD EVENT and ADD TARGET. Until 2026-08-25 this method's
    /// body emitted the bare form, so every deploy button that passed a predicate failed at parse
    /// time with "Msg 156, Incorrect syntax near the keyword 'WHERE'" and created nothing. PROVED
    /// live against MSI\NEW2022 on 2026-08-25: the old shape returned Msg 156/102/319 and left
    /// <c>sys.server_event_sessions</c> with zero matching rows; the shape below created and
    /// started both sessions. The predicate-free button (Deadlock) always worked, which is why the
    /// defect survived: two of the three buttons were broken and the third was the one people tried.
    ///
    /// Extracted from <see cref="CreateSessionAsync"/> so the emitted text is assertable without a
    /// SQL Server. A test that can only reach this SQL through an open connection is a test nobody
    /// runs in CI, and that is how the bare WHERE shipped.
    ///
    /// <para><b>ESCAPED SINCE 2026-09-01 (ruling F-D).</b> <paramref name="sessionName"/> now
    /// goes through <see cref="BracketQuote"/> in identifier position and
    /// <see cref="QuoteLiteral"/> inside the .xel filename literal, so a hostile name stays one
    /// identifier and one literal. Before that it was interpolated raw into both, and it is NOT a
    /// hardcoded literal on every path: the Alerts deploy buttons pass constants, but XEvents.razor
    /// passes <c>NewSessionName</c>, a free-text input the operator types. PROVED live on
    /// MSI\NEW2022 on 2026-08-25 by typing a name containing <c>]</c>: this method emitted a
    /// three-statement batch, the injected SELECT ran, and one CreateSessionAsync call created TWO
    /// event sessions. It was NOT privilege escalation and NOT reachable in a community build —
    /// the caller is gated on <c>run_scripts</c>, the permission that already grants arbitrary
    /// T-SQL, and buildprofile.targets Content-Removes Pages/XEvents.razor from community — which
    /// is why it was a bonus find rather than the lane's headline. An earlier lane report claimed
    /// every caller passed a literal, which was false. The escaping is pinned by
    /// XEventIdentifierEscapingTests, which asserts the emitted text for all five lifecycle
    /// statements and keeps a control that flags the pre-fix shape.</para>
    /// </summary>
    internal static string BuildCreateSessionSql(string sessionName, string eventName, string predicate = "")
    {
        var eventClause = string.IsNullOrWhiteSpace(predicate)
            ? $"sqlserver.{eventName}"
            : $"sqlserver.{eventName}(WHERE {predicate})";

        return $@"
                CREATE EVENT SESSION {BracketQuote(sessionName)} ON SERVER
                ADD EVENT {eventClause}
                ADD TARGET package0.event_file(SET filename = '{QuoteLiteral(sessionName)}.xel', max_file_size = 10, max_rollover_files = 5)
                WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, STARTUP_STATE = OFF)";
    }

    /// <summary>
    /// Create a new XEvent session with basic template
    /// </summary>
    public async Task<string> CreateSessionAsync(string connectionString, string sessionName, string eventName, string predicate = "")
    {
        // Statement built and journaled BEFORE the connection is opened. Building first is what
        // lets the attempt record carry the exact text; journaling first is what makes "no
        // statement executes unjournaled" true rather than aspirational.
        var sql = BuildCreateSessionSql(sessionName, eventName, predicate);
        var server = ServerFor(connectionString);
        _journal?.RecordAttempt(Surface, "create", server, sql, $"SessionName={sessionName}; Event={eventName}");

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync();

            await RecordOutcomeAsync("create", server, sql, AuditLogService.DdlOutcomes.Succeeded);
            _logger.LogInformation("Created XEvent session: {SessionName}", sessionName);
            return $"Session '{sessionName}' created successfully";
        }
        catch (Exception ex)
        {
            var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
            await RecordOutcomeAsync("create", server, sql, AuditLogService.DdlOutcomes.Failed, exSafe);
            _logger.LogError(ex, "Error creating XEvent session {SessionName}", sessionName);
            return $"Error: {exSafe}";
        }
    }


    /// <summary>
    /// Builds the statement issued by <see cref="StartSessionAsync"/>. Extracted for the same
    /// reason <see cref="BuildCreateSessionSql"/> was: SQL only reachable through an open
    /// connection is SQL no CI run ever reads, and that is the condition under which both the
    /// bare WHERE and the unescaped identifier shipped.
    /// </summary>
    internal static string BuildStartSessionSql(string sessionName) =>
        $"ALTER EVENT SESSION {BracketQuote(sessionName)} ON SERVER STATE = START";

    /// <summary>Builds the statement issued by <see cref="StopSessionAsync"/>.</summary>
    internal static string BuildStopSessionSql(string sessionName) =>
        $"ALTER EVENT SESSION {BracketQuote(sessionName)} ON SERVER STATE = STOP";

    /// <summary>Builds the statement issued by <see cref="DropSessionAsync"/>.</summary>
    internal static string BuildDropSessionSql(string sessionName) =>
        $"DROP EVENT SESSION {BracketQuote(sessionName)} ON SERVER";

    /// <summary>
    /// Builds the statement issued by <see cref="SetStartupStateAsync"/>. The state is derived
    /// from a bool here, never interpolated from caller text, so ON/OFF is the only thing that
    /// can land in that position.
    /// </summary>
    internal static string BuildStartupStateSql(string sessionName, bool startupOn) =>
        $"ALTER EVENT SESSION {BracketQuote(sessionName)} ON SERVER WITH (STARTUP_STATE = {(startupOn ? "ON" : "OFF")})";

    /// <summary>
    /// Start an XEvent session
    /// </summary>
    public async Task<string> StartSessionAsync(string connectionString, string sessionName)
    {
        var sql = BuildStartSessionSql(sessionName);
        var server = ServerFor(connectionString);
        _journal?.RecordAttempt(Surface, "start", server, sql, $"SessionName={sessionName}");

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync();

            await RecordOutcomeAsync("start", server, sql, AuditLogService.DdlOutcomes.Succeeded);
            _captures?.Add(server, sessionName);
            return $"Session '{sessionName}' started";
        }
        catch (Exception ex)
        {
            var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
            await RecordOutcomeAsync("start", server, sql, AuditLogService.DdlOutcomes.Failed, exSafe);
            _logger.LogError(ex, "Error starting XEvent session {SessionName}", sessionName);
            return $"Error: {exSafe}";
        }
    }

    /// <summary>
    /// Stop an XEvent session
    /// </summary>
    public async Task<string> StopSessionAsync(string connectionString, string sessionName)
    {
        var sql = BuildStopSessionSql(sessionName);
        var server = ServerFor(connectionString);
        _journal?.RecordAttempt(Surface, "stop", server, sql, $"SessionName={sessionName}");

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync();

            await RecordOutcomeAsync("stop", server, sql, AuditLogService.DdlOutcomes.Succeeded);
            _captures?.Remove(server, sessionName);
            return $"Session '{sessionName}' stopped";
        }
        catch (Exception ex)
        {
            var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
            await RecordOutcomeAsync("stop", server, sql, AuditLogService.DdlOutcomes.Failed, exSafe);
            _logger.LogError(ex, "Error stopping XEvent session {SessionName}", sessionName);
            return $"Error: {exSafe}";
        }
    }

    /// <summary>
    /// Drop an XEvent session
    /// </summary>
    public async Task<string> DropSessionAsync(string connectionString, string sessionName)
    {
        var sql = BuildDropSessionSql(sessionName);
        var server = ServerFor(connectionString);
        _journal?.RecordAttempt(Surface, "drop", server, sql, $"SessionName={sessionName}");

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync();

            await RecordOutcomeAsync("drop", server, sql, AuditLogService.DdlOutcomes.Succeeded);
            _captures?.Remove(server, sessionName);
            return $"Session '{sessionName}' dropped";
        }
        catch (Exception ex)
        {
            var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
            await RecordOutcomeAsync("drop", server, sql, AuditLogService.DdlOutcomes.Failed, exSafe);
            _logger.LogError(ex, "Error dropping XEvent session {SessionName}", sessionName);
            return $"Error: {exSafe}";
        }
    }

    /// <summary>
    /// Get all defined XEvent sessions including stopped ones, with startup_state, from sys.server_event_sessions.
    /// Joins to sys.dm_xe_sessions to determine whether each session is currently running.
    /// </summary>
    public async Task<XeSessionList<XEventSessionInfo>> GetAllSessionsAsync(string connectionString)
    {
        var sessions = new XeSessionList<XEventSessionInfo>();
        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            // DR-1 (2026-10-09): ses.create_time, dm.total_events_emitted and dm.total_buffer_size_bytes do not exist
            // (Msg 207, proved read-only on NEW2022 and OLD2017). The create time is the running session's; no DMV
            // column holds an emitted-event count, so that reads 0.
            // Critic B3-C1: the VIEW SERVER STATE bit comes first, from the same batch (see GetSessionsAsync).
            const string sql = ViewServerStateSql + @"
                SELECT
                    ses.name                                                    AS Name,
                    ses.startup_state                                           AS StartupState,
                    dm.create_time                                              AS CreateTime,
                    CASE WHEN dm.name IS NOT NULL THEN 1 ELSE 0 END            AS IsRunning,
                    CAST(0 AS bigint)                                          AS TotalEventsEmitted,
                    CAST(ISNULL(dm.total_buffer_size, 0) AS bigint)            AS BufferSizeBytes
                FROM sys.server_event_sessions ses
                LEFT JOIN sys.dm_xe_sessions dm ON dm.name = ses.name
                ORDER BY ses.name";

            using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, connection);
            cmd.CommandTimeout = 30;
            using var reader = await cmd.ExecuteReaderAsync();
            sessions.ViewServerStateHeld = await ReadViewServerStateAsync(reader);
            while (await reader.ReadAsync())
            {
                sessions.Add(new XEventSessionInfo
                {
                    Name = reader.GetString(0),
                    StartupState = reader.GetBoolean(1),
                    CreateTime = reader.IsDBNull(2) ? DateTime.MinValue : reader.GetDateTime(2),
                    IsRunning = reader.GetInt32(3) == 1,
                    TotalEventsEmitted = reader.GetInt64(4),
                    BufferSizeBytes = reader.GetInt64(5)
                });
            }
        }
        catch (Exception ex)
        {
            throw ReadFailed(connectionString, ex);
        }
        _captures?.Reconcile(ServerFor(connectionString), sessions.Where(s => s.IsRunning).Select(s => s.Name));
        return sessions;
    }

    /// <summary>
    /// Critic B3-C1: the first statement of both session reads. 1 on Azure SQL Database (EngineEdition 5), else
    /// HAS_PERMS_BY_NAME for VIEW SERVER STATE. A separate result set, so an empty session list still carries it.
    /// </summary>
    internal const string ViewServerStateSql =
        "SET NOCOUNT ON; " +
        "SELECT CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN 1 " +
        "ELSE ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'), 0) END AS view_server_state; ";

    /// <summary>Reads the <see cref="ViewServerStateSql"/> row and moves the reader to the session list.</summary>
    private static async Task<bool> ReadViewServerStateAsync(SqlDataReader reader)
    {
        var held = await reader.ReadAsync() && !reader.IsDBNull(0) && Convert.ToInt32(reader.GetValue(0)) == 1;
        await reader.NextResultAsync();
        return held;
    }

    /// <summary>
    /// DR-1: a session read that fails is no longer swallowed into an empty list (that is what hid Msg 207 for every
    /// release). It is logged at warning with the SQL error number and rethrown with a sentence the page shows.
    /// </summary>
    private Exception ReadFailed(string connectionString, Exception ex)
    {
        var server = ServerFor(connectionString);
        var number = ex is SqlException sql ? sql.Number : 0;
        _logger.LogWarning(ex, "Could not read Extended Events sessions on {Server}: SQL error {Number}", server, number);
        return new InvalidOperationException(
            $"Could not read sessions on {server}" + (number != 0 ? $" (SQL error {number})" : "") + $": {ex.Message}", ex);
    }

    /// <summary>
    /// Sets STARTUP_STATE ON or OFF for an existing session.
    /// </summary>
    public async Task<string> SetStartupStateAsync(string connectionString, string sessionName, bool startupOn)
    {
        // T-SQL has no parameter form for an identifier, so the name is bracket-quoted at the
        // shared chokepoint instead. This path already doubled its ']' inline before 2026-09-01;
        // it now shares the helper the other four lifecycle statements use.
        var state = startupOn ? "ON" : "OFF";
        var sql = BuildStartupStateSql(sessionName, startupOn);
        var server = ServerFor(connectionString);
        // A startup-state flip persists across a service restart, so it is the one lifecycle change
        // an operator is most likely to inherit without knowing who made it. Journaled like the rest.
        _journal?.RecordAttempt(Surface, "startup-state", server, sql,
            $"SessionName={sessionName}; StartupState={state}");

        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            using var cmd = new SqlCommand(sql, connection);
            cmd.CommandTimeout = 30;
            await cmd.ExecuteNonQueryAsync();
            await RecordOutcomeAsync("startup-state", server, sql, AuditLogService.DdlOutcomes.Succeeded);
            _logger.LogInformation("Set startup state {State} for XEvent session {Name}", state, sessionName);
            return $"Startup state set to {state} for '{sessionName}'";
        }
        catch (Exception ex)
        {
            var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
            await RecordOutcomeAsync("startup-state", server, sql, AuditLogService.DdlOutcomes.Failed, exSafe);
            _logger.LogError(ex, "Error setting startup state for {SessionName}", sessionName);
            return $"Error: {exSafe}";
        }
    }

    /// <summary>
    /// Get predefined session templates
    /// </summary>
    public List<XEventTemplate> GetTemplates()
    {
        return new List<XEventTemplate>
        {
            new XEventTemplate
            {
                Name = "SQL Errors",
                Description = "Track all SQL errors",
                Events = new List<string> { "error_reported" },
                Predicate = "error_number > 0"
            },
            new XEventTemplate
            {
                Name = "Deadlock Monitor",
                Description = "Capture deadlock information",
                Events = new List<string> { "xml_deadlock_report" },
                Predicate = ""
            },
            new XEventTemplate
            {
                Name = "Statement Performance",
                Description = "Track slow statements",
                Events = new List<string> { "sql_statement_start", "sql_statement_end" },
                Predicate = "duration > 1000"
            },
            new XEventTemplate
            {
                Name = "Security Audit",
                Description = "Audit login/logout and security events",
                Events = new List<string> { "login", "logout", "audit_login_failed" },
                Predicate = ""
            },
            new XEventTemplate
            {
                Name = "Query Execution",
                Description = "Track query execution plans",
                Events = new List<string> { "sql_batch_starting", "sql_batch_completed" },
                Predicate = ""
            },
            new XEventTemplate
            {
                Name = "Blocking Monitor",
                Description = "Detect and track blocking",
                Events = new List<string> { "wait_info", "wait_info_external" },
                Predicate = "duration > 5000"
            }
        };
    }
}

/// <summary>
/// XEvent session model
/// </summary>
public class XEventSession
{
    public string Name { get; set; } = string.Empty;
    public DateTime CreateTime { get; set; }
    public bool IsEnabled { get; set; }
    public string? WaitType { get; set; }
    public long WaitTime { get; set; }
    public DateTime? DropEventTime { get; set; }
    public double TotalRuntimeMs { get; set; }
    public long TotalEventsEmitted { get; set; }
    public long BufferSizeBytes { get; set; }
}

/// <summary>
/// XEvent event definition
/// </summary>
public class XEventEvent
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;
}

/// <summary>
/// XEvent package
/// </summary>
public class XEventPackage
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Capabilities { get; set; }
}

/// <summary>
/// XEvent info
/// </summary>
public class XEventInfo
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Predefined XEvent template
/// </summary>
public class XEventTemplate
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Events { get; set; } = new();
    public string Predicate { get; set; } = string.Empty;
}

/// <summary>
/// A session list read together with the VIEW SERVER STATE bit from the same batch (critic B3-C1). Without the
/// permission sys.server_event_sessions returns no rows and no error, so an empty list is a clean claim only when
/// <see cref="ViewServerStateHeld"/> is true (CleanClaimKind.XeSessionsNone). Tests: CleanClaimBatchThreeTests (and the live step bw-clean-claim-xe-live.ps1).
/// </summary>
public sealed class XeSessionList<T> : List<T>
{
    /// <summary>True when the login holds VIEW SERVER STATE (or the server is Azure SQL Database).</summary>
    public bool ViewServerStateHeld { get; set; }
}

/// <summary>
/// Full XEvent session info — includes sessions that are defined but not running.
/// Sourced from sys.server_event_sessions joined to sys.dm_xe_sessions.
/// </summary>
public class XEventSessionInfo
{
    public string Name { get; set; } = string.Empty;
    public bool StartupState { get; set; }
    public DateTime CreateTime { get; set; }
    public bool IsRunning { get; set; }
    public long TotalEventsEmitted { get; set; }
    public long BufferSizeBytes { get; set; }
}
