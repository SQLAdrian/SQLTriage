/* In the name of God, the Merciful, the Compassionate */

using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    public class SqlServerConnectionFactory : IDbConnectionFactory
    {
        private readonly ServerConnectionManager? _serverConnectionManager;
        private readonly GlobalInstanceSelector? _instanceSelector;
        private byte[] _encryptedFallbackConnStr;   // AES-256-GCM encrypted in memory
        private readonly byte[] _memKey;             // Per-instance ephemeral key
        private bool _trustServerCertificate;
        // no-server-idle ruling: there is NO implicit "Server=." local default. A fallback connection
        // string is only present when one was explicitly configured (appsettings ConnectionStrings:SqlServer).
        // When false AND no server is configured in the manager, the factory is Unconfigured.
        private bool _hasFallback;

        /// <summary>
        /// Constructor for backward compatibility - creates factory without ServerConnectionManager.
        /// Uses the provided connection string directly.
        /// </summary>
        public SqlServerConnectionFactory(string? connectionString, bool trustServerCertificate = false)
        {
            _memKey = new byte[32];
            RandomNumberGenerator.Fill(_memKey);
            _trustServerCertificate = trustServerCertificate;
            _serverConnectionManager = null;
            SetFallback(connectionString, trustServerCertificate);
        }

        /// <summary>
        /// Constructor with ServerConnectionManager - uses the current server from the manager.
        /// </summary>
        public SqlServerConnectionFactory(ServerConnectionManager serverConnectionManager, GlobalInstanceSelector instanceSelector, string? fallbackConnectionString, bool trustServerCertificate = false)
        {
            _memKey = new byte[32];
            RandomNumberGenerator.Fill(_memKey);
            _serverConnectionManager = serverConnectionManager;
            _instanceSelector = instanceSelector;
            _trustServerCertificate = trustServerCertificate;
            SetFallback(fallbackConnectionString, trustServerCertificate);
        }

        /// <summary>
        /// Stores (or clears) the fallback connection string. An empty/whitespace value leaves the
        /// factory with NO fallback — the no-server-idle posture — rather than a local "Server=." default.
        /// </summary>
        private void SetFallback(string? connectionString, bool trustServerCertificate)
        {
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                _encryptedFallbackConnStr = MemEncrypt(BuildConnectionString(connectionString, trustServerCertificate));
                _hasFallback = true;
            }
            else
            {
                _encryptedFallbackConnStr = System.Array.Empty<byte>();
                _hasFallback = false;
            }
        }

        private string BuildConnectionString(string baseConnectionString, bool trustServerCertificate)
        {
            var builder = new SqlConnectionStringBuilder(baseConnectionString);
            builder.TrustServerCertificate = trustServerCertificate;

            // Enterprise Polish: Set Application Name for better observability in SQL traces/Audit
            if (string.IsNullOrEmpty(builder.ApplicationName) || builder.ApplicationName == ".Net SqlClient Data Provider")
            {
                builder.ApplicationName = "SQLTriage";
            }
            return builder.ConnectionString;
        }

        /// <summary>
        /// Creates a connection with a specific initial database context. Unopened, and UNGUARDED: pass only a
        /// system database here (<c>master</c>, <c>msdb</c>, <c>tempdb</c>, <c>model</c>). A database the instance
        /// may not have goes through <see cref="OpenForDatabaseAsync"/>; <c>OptionalDatabaseOpenCensusTests</c>
        /// fails for any caller that passes anything else without a named exemption.
        /// </summary>
        public IDbConnection CreateConnection(string initialDatabase)
        {
            var connectionString = GetCurrentConnectionString();
            var builder = new SqlConnectionStringBuilder(connectionString);
            builder.InitialCatalog = initialDatabase;
            return new SqlConnection(builder.ConnectionString);
        }

        /// <summary>
        /// Creates a connection to the server <see cref="GetCurrentConnectionString"/> resolves. The
        /// instance picked in <see cref="GlobalInstanceSelector"/> comes FIRST, then the current server,
        /// then the configured fallback string, then the first enabled record that lists a server. It
        /// throws when none of those exists (see <see cref="IsUnconfigured"/>).
        /// </summary>
        public IDbConnection CreateConnection()
        {
            var connectionString = GetCurrentConnectionString();
            return new SqlConnection(connectionString);
        }

        /// <summary>
        /// THE chokepoint for a panel's (or any caller's) initial database (I1, lane dashboards-sqlwatch-absent-db).
        /// Resolves the connection string ONCE, then hands it to <see cref="OptionalDatabaseGuard.Shared"/>: a
        /// system database opens directly; any other opens only after the guard's <c>master</c> read, as this
        /// same login on this same server, says it is ONLINE and <c>HAS_DBACCESS</c> = 1. Otherwise it throws
        /// <see cref="OptionalDatabaseUnavailableException"/> and no connection naming that database is attempted,
        /// so the client's error log gets no 18456 state 38 line. Returns the connection OPEN.
        /// </summary>
        public Task<SqlConnection> OpenForDatabaseAsync(string database, System.Threading.CancellationToken cancellationToken = default)
            => OptionalDatabaseGuard.Shared.OpenAsync(GetCurrentConnectionString(), database, cancellationToken);

        /// <summary>
        /// The guard's answer for <paramref name="database"/> on the server and login this factory resolves to,
        /// without opening it (the dashboard's panel-level gate uses this). Cached by the guard.
        /// </summary>
        public Task<OptionalDatabaseState> GetDatabaseStateAsync(string database, System.Threading.CancellationToken cancellationToken = default)
            => OptionalDatabaseGuard.Shared.CheckAsync(GetCurrentConnectionString(), database, cancellationToken);

        public async Task<IDbConnection> CreateConnectionAsync()
        {
            var connectionString = GetCurrentConnectionString();
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            return connection;
        }

        /// <summary>
        /// The connection string for the server this factory resolves to, in this order:
        /// (1) the instance picked in <see cref="GlobalInstanceSelector"/>, built from the enabled record
        /// that OWNS it (<see cref="SelectedServerResolver.OwnerOf"/>). A picked instance that no enabled
        /// record lists is passed over, and never gets another record's login;
        /// (2) the first server of <see cref="ServerConnectionManager.CurrentServer"/>;
        /// (3) the configured fallback connection string;
        /// (4) the first enabled record that lists a server, with its own first server
        /// (<see cref="SelectedServerResolver.FirstWithServer"/>);
        /// (5) otherwise it throws, before any network attempt.
        /// Tiers 1, 2 and 4 each build from a record that lists the server they name, which is the
        /// credential boundary stated at <see cref="SelectedServerResolver"/>.
        /// Connection strings are decrypted only at the moment of use and never logged.
        /// </summary>
        private string GetCurrentConnectionString()
        {
            // Tier 1: the dropdown selection, from the record that owns it.
            var selectedInstance = _instanceSelector?.SelectedInstance;
            if (!string.IsNullOrEmpty(selectedInstance) && _serverConnectionManager != null)
            {
                var owner = SelectedServerResolver.OwnerOf(
                    _serverConnectionManager.GetEnabledConnections(), selectedInstance);
                if (owner != null)
                    return owner.GetConnectionStringForDashboard(selectedInstance);
            }

            var currentServer = _serverConnectionManager?.CurrentServer;

            if (currentServer != null)
            {
                // Lane bundle-licence-seats (M2 + R11): CurrentServer IS the work view by id, so this is the current record's
                // first server THE SEAT RULE ADMITS, never the record's raw list. Paid: the live record, exactly as before.
                // Free: a trimmed view, or null when the record holds only refused servers (then tier 3/4 below). Guards:
                // FreeTierWorkableServersTests (the current-server and page-query-factory cases). This comment names no
                // underscore identifier on purpose: the determinant lint in ConnectionRetargetChokepointTests reads this body.
                var serverList = currentServer.GetServerList();
                if (serverList.Count > 0)
                {
                    var serverName = serverList[0];
                    return currentServer.GetConnectionStringForDashboard(serverName);
                }
            }

            // Nothing selected that an enabled record owns, and no current server with a server list.
            // SQLTriage has NO implicit local instance: the no-server-idle ruling removed the old
            // hard-coded "Server=." default. What remains, in order:
            //   tier 3, the configured fallback connection string;
            //   tier 4, the first enabled record that lists a server, with that record's own first
            //     server. A record with a blank list is skipped, so it cannot hide the records after it
            //     (defect C29, lane sweep2-sec1: this used to test only the first enabled record);
            //   otherwise throw. Throwing is deliberate: it fails BEFORE any network attempt.
            // IsUnconfigured asks the same question through the same resolver call, so a caller that
            // checks it first never reaches the throw.
            if (_hasFallback)
                return MemDecrypt(_encryptedFallbackConnStr);

            var first = SelectedServerResolver.FirstWithServer(_serverConnectionManager?.GetEnabledConnections());
            if (first != null)
                return first.Record.GetConnectionStringForDashboard(first.Server);

            throw new SQLTriage.Data.Services.AuthoredInvalidOperationException(
                "SQLTriage has no server configured. Add a server on the Servers page before opening a connection.");
        }

        /// <summary>
        /// True when this factory can resolve NO connection: no fallback connection string was
        /// configured AND no enabled record lists a server. It asks the tail of
        /// <see cref="GetCurrentConnectionString"/>'s question through the same
        /// <see cref="SelectedServerResolver.FirstWithServer"/> call, so when this is false the tail
        /// does not throw. This is the no-server-idle posture: <see cref="CreateConnection()"/> throws
        /// instead of falling back to a local "Server=." default.
        ///
        /// <para>Who checks it, named by what they call (re-derived 2026-09-22; a list, so re-derive it
        /// before relying on it): <c>MetricHistoryCollectorService</c>, <c>ServerModeService</c> and
        /// <c>WindowsServiceHost</c> test this property before they open a connection.
        /// <c>AlertEvaluationService</c> and <c>ScheduledTaskEngine</c> do NOT: they test the connection
        /// manager's enabled list directly. <c>NoServerIdleTests</c> and <c>SelectedServerResolverTests</c>
        /// cover it.</para>
        /// </summary>
        public bool IsUnconfigured
        {
            get
            {
                if (_hasFallback) return false;
                return SelectedServerResolver.FirstWithServer(_serverConnectionManager?.GetEnabledConnections()) == null;
            }
        }

        /// <summary>
        /// Creates and opens a new async SQL connection.
        /// </summary>
        public async Task<SqlConnection> CreateAndOpenConnectionAsync()
        {
            var connectionString = GetCurrentConnectionString();
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            return connection;
        }

        /// <summary>
        /// Updates the fallback connection string without requiring a restart.
        /// The new value is immediately encrypted in memory.
        /// </summary>
        public void UpdateConnectionString(string? newConnectionString, bool trustServerCertificate)
        {
            _trustServerCertificate = trustServerCertificate;
            SetFallback(newConnectionString, trustServerCertificate);
        }

        public string DataSourceType => "SqlServer";

        /// <summary>
        /// Returns the server name from the current connection for display purposes.
        /// If a server is selected in ServerConnectionManager, returns that server's name.
        /// Otherwise returns the fallback server name.
        /// Does NOT expose the full connection string (which may contain credentials).
        /// </summary>
        public string ServerName
        {
            get
            {
                var currentServer = _serverConnectionManager?.CurrentServer;
                if (currentServer != null)
                {
                    var serverList = currentServer.GetServerList();
                    if (serverList.Count > 0)
                    {
                        return serverList[0];
                    }
                }

                try
                {
                    var builder = new SqlConnectionStringBuilder(MemDecrypt(_encryptedFallbackConnStr));
                    return builder.DataSource;
                }
                catch
                {
                    return "Unknown";
                }
            }
        }

        /// <summary>
        /// Gets the current server connection if one is selected, otherwise null.
        /// </summary>
        public ServerConnection? CurrentServer => _serverConnectionManager?.CurrentServer;

        // ──────────────── In-Memory AES-256-GCM Encryption ──────────────

        private byte[] MemEncrypt(string plainText)
        {
            var plain = Encoding.UTF8.GetBytes(plainText);
            var result = AesGcmHelper.Encrypt(plain, _memKey);
            CryptographicOperations.ZeroMemory(plain);
            return result;
        }

        private string MemDecrypt(byte[] blob)
        {
            var plain = AesGcmHelper.Decrypt(blob, _memKey);
            var result = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return result;
        }

        /// <summary>
        /// Scrubs a connection string for safe logging — removes Password and User ID values.
        /// </summary>
        internal static string ScrubForLog(string connectionString)
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(connectionString);
                if (!string.IsNullOrEmpty(builder.Password))
                    builder.Password = "********";
                if (!string.IsNullOrEmpty(builder.UserID))
                    builder.UserID = "****";
                return builder.ConnectionString;
            }
            catch
            {
                return "[scrubbed]";
            }
        }
    }
}
