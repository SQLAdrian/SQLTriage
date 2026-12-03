/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>
    /// Checks database availability on the target SQL Server.
    /// Results are cached to avoid repeated queries.
    /// </summary>
    public class DatabaseAvailabilityService
    {
        private readonly IDbConnectionFactory _connectionFactory;
        private readonly ServerConnectionManager? _serverConnectionManager;
        private readonly Dictionary<string, bool> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, bool>> _serverCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private readonly ILogger<DatabaseAvailabilityService>? _logger;
        // SB-18: servers whose probe failure was already logged at Warning in this process (once per server).
        private readonly HashSet<string> _warnedServers = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Test seam: how the by-server probe opens its connection. Production opens it for real.</summary>
        internal Func<SqlConnection, CancellationToken, Task> OpenProbeAsync { get; set; } = (c, ct) => c.OpenAsync(ct);

        public DatabaseAvailabilityService(IDbConnectionFactory connectionFactory, ServerConnectionManager? serverConnectionManager = null,
            ILogger<DatabaseAvailabilityService>? logger = null)
        {
            _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _serverConnectionManager = serverConnectionManager;
            _logger = logger;
        }

        /// <summary>
        /// Checks if a database exists on the target server.
        /// Results are cached for the lifetime of the service.
        /// </summary>
        public async Task<bool> DatabaseExistsAsync(
            string databaseName,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (_cache.TryGetValue(databaseName, out var cached))
                    return cached;
            }

            bool exists = false;

            // Check all enabled connections — nav initialises before CurrentServer is set by the toolbar,
            // so checking only the "current" connection misses servers added before the first dashboard loads.
            if (_serverConnectionManager != null)
            {
                var connections = _serverConnectionManager.GetEnabledConnections();
                foreach (var serverConn in connections)
                {
                    try
                    {
                        var connStr = serverConn.GetConnectionString(serverConn.GetServerList().FirstOrDefault() ?? "", "master");
                        using var sqlConn = new SqlConnection(connStr);
                        await sqlConn.OpenAsync(cancellationToken);
                        using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + "SELECT database_id FROM sys.databases WHERE name = @dbName;", sqlConn);
                        cmd.Parameters.AddWithValue("@dbName", databaseName);
                        cmd.CommandTimeout = 10;
                        var result = await cmd.ExecuteScalarAsync(cancellationToken);
                        if (result != null && result != DBNull.Value) { exists = true; break; }
                    }
                    catch { /* connection unavailable — try next */ }
                }
            }
            else
            {
                // Fallback: single connection via factory
                try
                {
                    var sqlFactory = _connectionFactory as SqlServerConnectionFactory;
                    using var conn = sqlFactory != null
                        ? (SqlConnection)sqlFactory.CreateConnection("master")
                        : (SqlConnection)_connectionFactory.CreateConnection();
                    await conn.OpenAsync(cancellationToken);
                    using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + "SELECT database_id FROM sys.databases WHERE name = @dbName;", conn);
                    cmd.Parameters.AddWithValue("@dbName", databaseName);
                    cmd.CommandTimeout = 10;
                    var result = await cmd.ExecuteScalarAsync(cancellationToken);
                    exists = result != null && result != DBNull.Value;
                }
                catch { /* connection unavailable: the answer stays "not found", as on the per-connection path above */ }
            }

            // K5: a cancelled probe is not an answer. Without this test the "not found" of a probe the caller
            // abandoned was cached for the lifetime of the service. Guard: DataRootCancelledReadTests.
            if (cancellationToken.IsCancellationRequested) return false;

            lock (_lock) { _cache[databaseName] = exists; }
            return exists;
        }

        /// <summary>
        /// Checks if a database exists on a specific server.
        /// Results are cached per server for the lifetime of the service.
        /// </summary>
        public async Task<bool> DatabaseExistsOnServerAsync(
            string serverName,
            string databaseName,
            CancellationToken cancellationToken = default)
        {
            var cacheKey = $"{serverName}:{databaseName}";

            lock (_lock)
            {
                if (_serverCache.TryGetValue(serverName, out var serverDbs) &&
                    serverDbs.TryGetValue(databaseName, out var cached))
                    return cached;
            }

            try
            {
                // INV-8g (C10.7): the probe follows the server's own record (its credentials and its certificate
                // choice), or the one unregistered fallback, which validates the certificate. Loopback used to skip
                // validation silently. A SQL-login record now decrypts its password on this path.
                var record = _serverConnectionManager?.GetConnections()
                                 .FirstOrDefault(c => c.GetServerList().Contains(serverName, StringComparer.OrdinalIgnoreCase))
                             ?? ServerConnection.ForUnregistered(serverName);
                using var conn = new SqlConnection(record.GetConnectionString(serverName, "master"));
                await OpenProbeAsync(conn, cancellationToken);

                using var cmd = new SqlCommand(
                    SqlSessionSafety.DefaultPrefix + "SELECT database_id FROM sys.databases WHERE name = @dbName;", conn);
                cmd.Parameters.AddWithValue("@dbName", databaseName);
                cmd.CommandTimeout = 10;

                var result = await cmd.ExecuteScalarAsync(cancellationToken);
                bool exists = result != null && result != DBNull.Value;

                lock (_lock)
                {
                    if (!_serverCache.ContainsKey(serverName))
                        _serverCache[serverName] = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    _serverCache[serverName][databaseName] = exists;
                }

                return exists;
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, cancellationToken))
            {
                // K5: the caller left. Still "not found" and still not cached, and no probe failure is noted.
                // Census: CancelledReadLoggedAsFailureCensusTests. Guard: DataRootCancelledReadTests.
                CancellationClassifier.LogCoincident(_logger, ex);
                return false;
            }
            catch (Exception ex)
            {
                // Still "not found" to the caller, but a certificate failure is no longer silent (SB-18): logged once
                // per server per process at Warning; anything else at Debug. Guard: DatabaseAvailabilityCertificateWarningTests.
                NoteProbeFailure(serverName, ex);
                return false;
            }
        }

        private void NoteProbeFailure(string serverName, Exception ex)
        {
            if (_logger is null) return;
            var hint = FixHints.For(ex, FixContext.CheckRun);
            if (FixHints.OffersCertificateTrust(hint))
            {
                bool first;
                lock (_lock) first = _warnedServers.Add(serverName ?? string.Empty);
                if (first)
                    _logger.LogWarning("[DbAvailability] {Server}: {WhatHappened}", serverName, hint!.WhatHappened);
                return;
            }
            _logger.LogDebug(ex, "[DbAvailability] {Server}: probe failed", serverName);
        }

        /// <summary>
        /// Clears the cache. Call this when connections change.
        /// </summary>
        public void InvalidateCache()
        {
            lock (_lock)
            {
                _cache.Clear();
                _serverCache.Clear();
            }
        }
    }
}
