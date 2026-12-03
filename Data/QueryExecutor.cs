/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Polly;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Executes parameterized queries from the QueryStore against the configured database.
    /// Uses SQL Server via Microsoft.Data.SqlClient with async I/O for optimal performance.
    /// All exceptions are scrubbed to prevent connection string / credential leakage.
    /// </summary>
    public class QueryExecutor
    {
        /// <summary><c>MaxQueryRows</c> when it is absent or not a number (ConfigInt; ConfigIntKeyValueTests).</summary>
        public const int DefaultMaxQueryRows = 10000;

        private readonly int _commandTimeout;
        private readonly int _maxRows;
        private readonly IDbConnectionFactory _connectionFactory;
        private readonly DashboardConfigService _configService;
        private readonly AuditLogService? _auditLog;
        private readonly ServerConnectionManager _connectionManager;
        private readonly ResilienceService _resilience;

        public QueryExecutor(IDbConnectionFactory connectionFactory, DashboardConfigService configService, IConfiguration configuration, ServerConnectionManager connectionManager, ResilienceService resilience, AuditLogService? auditLog = null)
        {
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _configService = configService ?? throw new ArgumentNullException(nameof(configService));
            _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
            _resilience = resilience ?? throw new ArgumentNullException(nameof(resilience));
            _auditLog = auditLog;

            _commandTimeout = CheckTimeout.PanelSeconds(configuration);
            _maxRows = ConfigInt.Read(configuration, "MaxQueryRows", DefaultMaxQueryRows);
        }

        /// <summary>
        /// Executes a query by ID with the given filter parameters and returns a DataTable.
        /// Uses native async I/O - no Task.Run() wrapper needed for I/O-bound operations.
        /// </summary>
        public async Task<DataTable> ExecuteQueryAsync(
            string queryId,
            DashboardFilter filter,
            Dictionary<string, object>? additionalParams = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            var defaultDatabase = _configService.GetEffectiveDefaultDatabase(queryId);

            // Override with CurrentServer.Database if set (for Query Store database selection) —
            // UNLESS this panel explicitly opted out of the dashboard's database requirement
            // (requiresDatabase == ""), in which case it always runs against its own database.
            // See DashboardDatabaseResolver for the decision and why it exists.
            defaultDatabase = DashboardDatabaseResolver.Resolve(
                _configService.GetPanelRequiresDatabase(queryId),
                defaultDatabase,
                _connectionManager.CurrentServer?.Database);

            var dt = new DataTable();
            var startTime = DateTime.UtcNow;
            var serverName = (_connectionFactory as SqlServerConnectionFactory)?.ServerName ?? "unknown";
            var pipeline = _resilience.GetServerPipeline(serverName);

            return await RunOnPipelineAsync(pipeline, async ct =>
            {
                using var conn = await OpenPanelConnectionAsync(defaultDatabase, ct);

                // Resolve version-aware query after connection is open (major version for legacy fallback)
                int sqlMajorVersion = 0;
                if (Version.TryParse(conn.ServerVersion, out var sv))
                    sqlMajorVersion = sv.Major;
                var sql = _configService.GetQuery(queryId, _connectionFactory.DataSourceType, sqlMajorVersion);

                // No query registered for this id (e.g. a not-yet-wired stub panel): return empty.
                // Never execute with an empty CommandText — that throws "CommandText property has not
                // been initialized" and the raw exception leaks into the dashboard ("Data Load Warnings").
                if (string.IsNullOrWhiteSpace(sql))
                    return dt;

                using var cmd = (SqlCommand)conn.CreateCommand();
                // K10 (W5-01): a dashboard panel read runs on a MONITORED server, so it carries the session-safety
                // prefix (READ UNCOMMITTED + LOCK_TIMEOUT). WHAT THE PREFIX BOUNDS (gate A3, finding F3; PROVED on
                // SQL Server 2017, one run per shape): a lock wait ends with Msg 1222 after the lock timeout only for
                // statements that run AFTER the SET batch has run on that session. The first statement of a fresh or
                // pool-reset session can still wait to its CommandTimeout behind a schema-modification lock, as it did
                // before the prefix (the session's SETs had not run when it timed out). A site that runs the SET
                // batch first as its own batch (SqlSessionSafety.ApplyAsync callers such as AgentMailChainProbe;
                // ServerDocumentationService runs DefaultPrefix itself) is bounded from its first read. The same
                // line in the three readers below. Census: SessionSafetyCensusTests.
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + sql;
                cmd.CommandTimeout = _commandTimeout;
                cmd.Connection = conn;

                AddFilterParameters(cmd, filter);

                if (additionalParams != null)
                {
                    foreach (var kvp in additionalParams)
                    {
                        // Remove existing parameter if already added by AddFilterParameters to avoid duplicates
                        if (cmd.Parameters.Contains(kvp.Key))
                        {
                            cmd.Parameters.RemoveAt(kvp.Key);
                        }
                        AddParameter(cmd, kvp.Key, kvp.Value);
                    }
                }

                using var reader = await cmd.ExecuteReaderAsync(ct);
                int rowCount = 0;
                dt.BeginLoadData();

                using var schemaTable = reader.GetSchemaTable();
                if (schemaTable != null)
                {
                    foreach (DataRow schemaRow in schemaTable.Rows)
                    {
                        dt.Columns.Add(schemaRow["ColumnName"].ToString(), (Type)schemaRow["DataType"]);
                    }
                }

                var fieldCount = reader.FieldCount;
                var pool = ArrayPool<object>.Shared;
                var buffer = pool.Rent(fieldCount);
                try
                {
                    while (await reader.ReadAsync(ct))
                    {
                        if (++rowCount > _maxRows)
                        {
                            dt.EndLoadData();
                            _auditLog?.LogQueryExecution(queryId, (_connectionFactory as SqlServerConnectionFactory)?.ServerName ?? "unknown", false, DateTime.UtcNow - startTime, rowCount, $"Exceeded max rows ({_maxRows})");
                            throw new InvalidOperationException(
                                $"Query '{queryId}' returned more than {_maxRows} rows. Consider adding filters or pagination.");
                        }

                        reader.GetValues(buffer);
                        var row = dt.NewRow();
                        for (int i = 0; i < fieldCount; i++)
                        {
                            row[i] = buffer[i] is DBNull ? DBNull.Value : buffer[i];
                        }
                        dt.Rows.Add(row);
                    }
                }
                finally
                {
                    pool.Return(buffer, clearArray: true);
                }

                dt.EndLoadData();
                _auditLog?.LogQueryExecution(queryId, (_connectionFactory as SqlServerConnectionFactory)?.ServerName ?? "unknown", true, DateTime.UtcNow - startTime, rowCount);
                return dt;
            }, cancellationToken);
        }

        /// <summary>
        /// Executes a query by ID and maps each row to a typed object using the provided mapper function.
        /// </summary>
        public async Task<List<T>> ExecuteQueryAsync<T>(
            string queryId,
            DashboardFilter filter,
            Func<IDataReader, T> mapper,
            Dictionary<string, object>? additionalParams = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            var defaultDatabase = _configService.GetEffectiveDefaultDatabase(queryId);

            // Override with CurrentServer.Database if set (for Query Store database selection) —
            // UNLESS this panel explicitly opted out of the dashboard's database requirement
            // (requiresDatabase == ""), in which case it always runs against its own database.
            // See DashboardDatabaseResolver for the decision and why it exists.
            defaultDatabase = DashboardDatabaseResolver.Resolve(
                _configService.GetPanelRequiresDatabase(queryId),
                defaultDatabase,
                _connectionManager.CurrentServer?.Database);

            var serverName = (_connectionFactory as SqlServerConnectionFactory)?.ServerName ?? "unknown";
            var pipeline = _resilience.GetServerPipeline(serverName);

            return await RunOnPipelineAsync(pipeline, async ct =>
            {
                var results = new List<T>();
                using var conn = await OpenPanelConnectionAsync(defaultDatabase, ct);

                // Resolve version-aware query after connection is open
                int sqlMajorVersion = 0;
                if (Version.TryParse(conn.ServerVersion, out var sv))
                    sqlMajorVersion = sv.Major;
                var sql = _configService.GetQuery(queryId, _connectionFactory.DataSourceType, sqlMajorVersion);

                // No query registered for this id (e.g. a not-yet-wired stub panel): return empty.
                // Never execute with an empty CommandText — see ExecuteQueryAsync(DataTable) above.
                if (string.IsNullOrWhiteSpace(sql))
                    return results;

                using var cmd = (SqlCommand)conn.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + sql;   // K10 (W5-01)
                cmd.CommandTimeout = _commandTimeout;
                cmd.Connection = conn;

                AddFilterParameters(cmd, filter);

                if (additionalParams != null)
                {
                    foreach (var kvp in additionalParams)
                    {
                        AddParameter(cmd, kvp.Key, kvp.Value);
                    }
                }

                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    results.Add(mapper(reader));
                }

                return results;
            }, cancellationToken);
        }

        /// <summary>
        /// Executes a query and returns a single scalar value.
        /// </summary>
        public async Task<T?> ExecuteScalarAsync<T>(
            string queryId,
            DashboardFilter filter,
            Dictionary<string, object>? additionalParams = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            var sql = _configService.GetQuery(queryId, _connectionFactory.DataSourceType);
            // No query registered for this id (e.g. a not-yet-wired stub panel): return empty
            // rather than executing an empty CommandText (which throws and leaks to the UI).
            if (string.IsNullOrWhiteSpace(sql))
                return default;
            var defaultDatabase = _configService.GetEffectiveDefaultDatabase(queryId);

            // Override with CurrentServer.Database if set (for Query Store database selection) —
            // UNLESS this panel explicitly opted out of the dashboard's database requirement
            // (requiresDatabase == ""), in which case it always runs against its own database.
            // See DashboardDatabaseResolver for the decision and why it exists.
            defaultDatabase = DashboardDatabaseResolver.Resolve(
                _configService.GetPanelRequiresDatabase(queryId),
                defaultDatabase,
                _connectionManager.CurrentServer?.Database);

            var serverName = (_connectionFactory as SqlServerConnectionFactory)?.ServerName ?? "unknown";
            var pipeline = _resilience.GetServerPipeline(serverName);

            return await RunOnPipelineAsync(pipeline, async ct =>
            {
                using var conn = await OpenPanelConnectionAsync(defaultDatabase, ct);

                using var cmd = (SqlCommand)conn.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + sql;   // K10 (W5-01)
                cmd.CommandTimeout = _commandTimeout;
                cmd.Connection = conn;

                AddFilterParameters(cmd, filter);

                if (additionalParams != null)
                {
                    foreach (var kvp in additionalParams)
                    {
                        AddParameter(cmd, kvp.Key, kvp.Value);
                    }
                }

                var result = await cmd.ExecuteScalarAsync(ct);
                if (result == null || result == DBNull.Value)
                    return default(T);

                return (T)Convert.ChangeType(result, typeof(T));
            }, cancellationToken);
        }

        /// <summary>
        /// Returns the distinct sql_instance values recorded in the SQLWATCH snapshot header table of ONE
        /// NAMED CONNECTION, without touching the process-wide current server. These are the real
        /// @@SERVERNAME values SQLWATCH stored; they may differ from the user-configured connection names
        /// (IP addresses, aliases, FQDNs).
        ///
        /// <para><b>It never opens SQLWATCH on an instance that cannot.</b> It used to probe by connecting
        /// with <c>InitialCatalog=SQLWATCH</c>, which on an instance without SQLWATCH (or a login that
        /// cannot open it) is a login failure: one 18456 state 38 line in the client's error log per
        /// service start per instance. It now asks <see cref="OptionalDatabaseGuard"/> from <c>master</c>
        /// first and opens SQLWATCH only after a yes (lane dashboards-sqlwatch-absent-db, I1). The
        /// parameterless overload that connected through the factory had no caller and is deleted.</para>
        ///
        /// <para><b>Why this overload exists.</b> The dashboard's discovery loop used to steer the
        /// parameterless probe above by writing <c>ServerConnectionManager.SetCurrentServer</c>
        /// once per enabled connection — using a process-wide singleton as an argument. That walked
        /// every open screen's connection across the estate on any dashboard load, and it was the
        /// fifth ungated write of that edge. It was also unreliable as steering:
        /// <c>SqlServerConnectionFactory.GetCurrentConnectionString</c> consults
        /// <c>GlobalInstanceSelector</c> FIRST, so whenever an instance was selected the loop
        /// probed that instance's connection N times instead of each connection once.</para>
        ///
        /// <para>Returns an empty list on any error, exactly as the parameterless overload does, so
        /// callers can fall back to the user-configured names.</para>
        /// </summary>
        /// <param name="connection">The connection to probe.</param>
        /// <param name="serverName">
        /// Which server string within that connection to use. Null takes the first — a connection
        /// holds a LIST of server strings, and the discovery loop has always probed one of them.
        /// </param>
        public async Task<List<string>> GetSqlWatchInstanceNamesAsync(
            ServerConnection connection,
            string? serverName = null,
            CancellationToken cancellationToken = default)
        {
            const string sql = "SELECT DISTINCT sql_instance FROM dbo.sqlwatch_logger_snapshot_header ORDER BY sql_instance";
            var results = new List<string>();
            if (connection == null) return results;

            try
            {
                var target = serverName;
                if (string.IsNullOrWhiteSpace(target))
                {
                    var list = connection.GetServerList();
                    if (list.Count == 0) return results;
                    target = list[0];
                }

                using var conn = await OptionalDatabaseGuard.Shared.OpenAsync(
                    connection.GetConnectionString(target!, "master"), "SQLWATCH", cancellationToken);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + sql;   // K10 (W5-01)
                cmd.CommandTimeout = 10;
                cmd.Connection = conn;
                using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (!reader.IsDBNull(0))
                        results.Add(reader.GetString(0));
                }
            }
            catch
            {
                // Unreachable server, no SQLWATCH (the guard's OptionalDatabaseUnavailableException),
                // bad credentials — all the same answer to the caller: no discovered names, fall back to
                // the configured ones. Scrubbed by
                // omission; this method never surfaces a connection string in an exception.
            }
            return results;
        }

        /// <summary>
        /// The ONE way this class opens a panel's connection (the three ExecuteXxx methods call it after
        /// <see cref="DashboardDatabaseResolver.Resolve"/>). Through <see cref="SqlServerConnectionFactory"/>
        /// it goes to <see cref="SqlServerConnectionFactory.OpenForDatabaseAsync"/>, so a database the
        /// instance cannot open for this login is never named at login: the caller gets
        /// <see cref="OptionalDatabaseUnavailableException"/> (the I6 text) instead of an 18456 state 38
        /// line in the client's error log. Any other factory has no database overload and opens its own
        /// default, exactly as before.
        /// </summary>
        private async Task<SqlConnection> OpenPanelConnectionAsync(string database, System.Threading.CancellationToken ct)
        {
            if (_connectionFactory is SqlServerConnectionFactory sqlFactory)
                return await sqlFactory.OpenForDatabaseAsync(database, ct);

            var conn = (SqlConnection)_connectionFactory.CreateConnection();
            try
            {
                await conn.OpenAsync(ct);
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Adds the standard dashboard filter parameters to the command.
        /// @SqlInstance is a comma-separated string used with STRING_SPLIT in SQL Server queries.
        /// </summary>
        private void AddFilterParameters(IDbCommand cmd, DashboardFilter filter)
        {
            AddParameter(cmd, "@TimeFrom", filter.TimeFrom.ToString("yyyy-MM-dd HH:mm:ss"));
            AddParameter(cmd, "@TimeTo", filter.TimeTo.ToString("yyyy-MM-dd HH:mm:ss"));

            // SQL Server queries use STRING_SPLIT(@SqlInstance, ',')
            var joined = filter.Instances.Length > 0 ? string.Join(",", filter.Instances) : "";
            AddParameter(cmd, "@SqlInstance", joined);

            AddParameter(cmd, "@AggMin", filter.AggregationMinutes);

            // Add @TopRows parameter for queries that limit results
            AddParameter(cmd, "@TopRows", _maxRows);
        }

        /// <summary>
        /// Adds a parameter to the command in a provider-agnostic way.
        /// </summary>
        private static void AddParameter(IDbCommand cmd, string name, object value)
        {
            var param = cmd.CreateParameter();
            param.ParameterName = name;
            param.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(param);
        }

        /// <summary>
        /// Runs an operation on a per-server resilience pipeline, translating Polly's
        /// circuit-open exception into a human-readable message at the query boundary
        /// (see <see cref="ResilienceService.FriendlyCircuitMessage"/>). The breaker's
        /// behaviour is unchanged — this only rewrites the message users would otherwise
        /// see as the raw "The circuit is now open and is not allowing calls." string.
        /// </summary>
        private static async Task<TResult> RunOnPipelineAsync<TResult>(
            ResiliencePipeline pipeline,
            Func<System.Threading.CancellationToken, ValueTask<TResult>> operation,
            System.Threading.CancellationToken cancellationToken)
        {
            try
            {
                return await pipeline.ExecuteAsync(operation, cancellationToken);
            }
            catch (Polly.CircuitBreaker.BrokenCircuitException ex)
            {
                throw new InvalidOperationException(ResilienceService.FriendlyCircuitMessage(ex), ex);
            }
        }

        // ──────────────── Exception Scrubbing ──────────────

        private static readonly Regex ConnStrPattern = new(
            @"(Password|Pwd|User Id|UID)\s*=\s*[^;]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // SQL Server's own "Login failed for user 'X'" text is not a connection-string key=value
        // pair (ConnStrPattern doesn't match it) but on a Windows/AD login it embeds the OS account
        // name (e.g. "Login failed for user 'MSI\afsul'") — the same class of leak, surfaced by a
        // dashboard panel that connects to a database the server doesn't have. Scrub the quoted
        // name, keep the rest of the message (still useful to say WHICH failure this is).
        private static readonly Regex LoginFailedUserPattern = new(
            @"(Login failed for user\s*)'[^']*'",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Scrubs connection strings, passwords, credentials, and login account names from
        /// exception messages before they propagate to the UI or log output.
        /// </summary>
        internal static string ScrubExceptionMessage(string? message)
        {
            if (string.IsNullOrEmpty(message)) return message ?? "";
            var scrubbed = ConnStrPattern.Replace(message, "$1=********");
            scrubbed = LoginFailedUserPattern.Replace(scrubbed, "$1'********'");
            return scrubbed;
        }

        /// <summary>
        /// Wraps an exception with scrubbed message if it contains credential information.
        /// </summary>
        internal static Exception ScrubException(Exception ex)
        {
            var scrubbed = ScrubExceptionMessage(ex.Message);
            if (scrubbed == ex.Message) return ex;
            return new InvalidOperationException(scrubbed, ex.InnerException);
        }
    }
}
