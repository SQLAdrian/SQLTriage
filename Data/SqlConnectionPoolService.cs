/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data
{
    /// <summary>
    /// The CONCURRENCY GATE for connections to monitored servers: at most <c>ConnectionPool:MaxPerServer</c> rented
    /// connections per server (default 13) and <c>ConnectionPool:MaxGlobal</c> in all (default 100); a rent past either cap
    /// waits up to <c>ConnectionPool:TimeoutSeconds</c> for a return, then throws <see cref="TimeoutException"/>.
    ///
    /// <para><b>THE INVARIANT (lane bundle-alert-round-trips, member R, 2026-10-26).</b> A rent issues NO SQL command of its
    /// own, and no session state a borrower leaves behind reaches the next borrower unannounced. So a rent OPENS a
    /// <see cref="SqlConnection"/> and a return CLOSES it: the physical connection goes back to SqlClient's own pool, and its
    /// next open carries the TDS RESETCONNECTION flag on its first request, at no extra round trip.</para>
    ///
    /// <para><b>Why the reset moved (history kept).</b> Until this lane the pool kept connections OPEN in per-server idle
    /// queues, so SqlClient's reset never ran, and it issued its own reset batch (<c>USE [db]</c> plus ten SETs and a
    /// rollback, <c>SessionResetSql</c>) on every reuse: one extra, un-budgeted round trip per rent, about 24,800 a day per
    /// server from the alert loop alone. MEASURED (brief F3, critic C14, both local instances, both SqlClients): after a
    /// borrower set SERIALIZABLE, LOCK_TIMEOUT, ROWCOUNT, TEXTSIZE, DEADLOCK_PRIORITY, XACT_ABORT, NOCOUNT, ANSI_WARNINGS,
    /// ANSI_NULLS, QUOTED_IDENTIFIER, USE tempdb and BEGIN TRAN, the next open of the SAME physical connection read back the
    /// defaults, master and no transaction, and <c>ServerRoundtrips</c> for that open plus one query was 1. The native reset
    /// also clears #temp tables and CONTEXT_INFO, which the old reset did not.</para>
    ///
    /// <para>⚠ <b>WHAT THE NATIVE RESET DOES NOT DO, and who covers it.</b> (1) The TRANSACTION ISOLATION LEVEL survives it
    /// (PROVED, same probes). It is covered by the callers: every command on a rented connection sets its own isolation
    /// level first (<see cref="SqlSessionSafety.DefaultPrefix"/>, or <see cref="SqlSessionSafety.BuildPrefix"/>, which since
    /// this lane sets READ COMMITTED explicitly when READ UNCOMMITTED is off). (2) A T-SQL <c>BEGIN TRAN</c> left open is NOT
    /// rolled back at close (critic C2, PROVED): it is rolled back at the next reuse of that physical connection, before the
    /// next borrower's first statement, or when SqlClient prunes the idle connection. The old pool also rolled back only at
    /// the next rent or at its idle cleanup, so this is no later than before.</para>
    ///
    /// <para><b>Guards, by their real names.</b> <c>SqlConnectionPoolServiceTests</c> (the caps, the wait, the timeout and the
    /// slot release, no server needed, through <see cref="OpenOverrideForTests"/>); <c>SqlConnectionPoolNativeResetLiveTests</c>
    /// (each state above read back on the same spid, the transaction, a session killed while idle, ServerRoundtrips = 1,
    /// armed by <c>SQLTRIAGE_LIVE_INSTANCE</c>); <c>SessionSafetyCensusTests</c> sees no command site in this type.</para>
    /// </summary>
    public class SqlConnectionPoolService : IDisposable
    {
        /// <summary>The per-server cap when neither <c>ConnectionPool:MaxPerServer</c> nor <c>ConnectionPool:MaxSize</c> is a number.</summary>
        public const int DefaultMaxPerServer = 13;

        private readonly ConcurrentDictionary<string, int> _connectionCounts = new();
        private readonly int _maxPerServer;
        private readonly int _maxGlobal;
        private readonly TimeSpan _connectionTimeout;
        private readonly ILogger<SqlConnectionPoolService> _logger;
        private volatile bool _disposed;

        // Atomic total-connection counter across all servers.
        private int _totalActiveConnections;

        /// <summary>
        /// Connection slots held by renters right now, across all servers (a returned connection holds none: it is closed
        /// and back in SqlClient's pool). Read-only test/diagnostic seam, so leak regressions (the counter drifting up to
        /// MaxGlobal until the pool wedges) can be asserted without a live SQL Server.
        /// </summary>
        public int TotalActiveConnections => Volatile.Read(ref _totalActiveConnections);

        /// <summary>Per-server slots held by renters for the given connection string (diagnostic seam).</summary>
        public int ActiveCountForServer(string connectionString)
            => _connectionCounts.TryGetValue(GetConnectionKey(connectionString), out var n) ? n : 0;

        /// <summary>
        /// Test seam (the house pattern; production never sets it): stands in for the OPEN alone, so the caps, the wait and
        /// the slot release can be exercised without a server. Null = <c>new SqlConnection(cs)</c> + <c>OpenAsync</c>.
        /// </summary>
        internal Func<string, CancellationToken, Task<IDbConnection>>? OpenOverrideForTests { get; set; }

        // Global lock used to make the count-check → increment sequence atomic,
        // preventing TOCTOU races when multiple callers acquire simultaneously.
        private readonly object _countLock = new();

        // Signals waiting callers when a slot is released.
        private readonly SemaphoreSlim _returnSignal = new(0);

        public SqlConnectionPoolService(IConfiguration configuration, ILogger<SqlConnectionPoolService> logger)
        {
            _logger = logger;
            // A value that is not a number reads as absent (ConfigInt; ConfigIntKeyValueTests): a typo never stops startup.
            _maxPerServer = ConfigInt.Read(configuration, "ConnectionPool:MaxPerServer",
                              ConfigInt.Read(configuration, "ConnectionPool:MaxSize", DefaultMaxPerServer));
            _maxGlobal = ConfigInt.Read(configuration, "ConnectionPool:MaxGlobal", 100);
            _connectionTimeout = TimeSpan.FromSeconds(ConfigInt.Read(configuration, "ConnectionPool:TimeoutSeconds", 30));
            // ConnectionPool:MinSize and ConnectionPool:IdleTimeoutMinutes configured the idle queues this type no longer
            // keeps; idle connections are SqlClient's to keep and prune now, so both keys are read by nothing.
        }

        /// <summary>
        /// Takes a slot and opens a connection. When the pool is saturated, blocks up to <see cref="_connectionTimeout"/>
        /// waiting for a slot to be released. Throws <see cref="TimeoutException"/> if the wait expires: the caller gets a
        /// clean, retryable failure instead of a leaked untracked connection. Issues no SQL command (see the class remarks).
        /// </summary>
        public async Task<IDbConnection> GetConnectionAsync(string connectionString, CancellationToken cancellationToken = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SqlConnectionPoolService));

            var connectionKey = GetConnectionKey(connectionString);

            while (true)
            {
                // 1. Atomically check-and-increment the count to avoid TOCTOU race.
                //    Rent fails if EITHER per-server OR global cap is hit.
                bool slotAcquired = false;
                bool perServerSaturated = false;
                lock (_countLock)
                {
                    var perServerCount = _connectionCounts.GetOrAdd(connectionKey, 0);
                    var totalCount = _totalActiveConnections;
                    if (perServerCount >= _maxPerServer)
                    {
                        perServerSaturated = true;
                    }
                    else if (totalCount >= _maxGlobal)
                    {
                        // globalSaturated — handled by the else branch in the warning below
                    }
                    else
                    {
                        _connectionCounts.AddOrUpdate(connectionKey, 1, (k, v) => v + 1);
                        Interlocked.Increment(ref _totalActiveConnections);
                        slotAcquired = true;
                    }
                }

                if (slotAcquired)
                {
                    try
                    {
                        var open = OpenOverrideForTests;
                        if (open != null) return await open(connectionString, cancellationToken);
                        // A physical connection SqlClient reuses from its own pool is reset by the RESETCONNECTION flag
                        // on its first request: no command here (class remarks).
                        var connection = new SqlConnection(connectionString);
                        try
                        {
                            await connection.OpenAsync(cancellationToken);
                        }
                        catch
                        {
                            connection.Dispose();
                            throw;
                        }
                        return connection;
                    }
                    catch
                    {
                        // Failed to open — release the slot reserved above.
                        ReleaseSlot(connectionKey);
                        if (!_disposed) _returnSignal.Release();
                        throw;
                    }
                }

                // 2. Pool saturated — block until a slot is released.
                if (perServerSaturated)
                    _logger.LogWarning("[POOL] Per-server cap reached ({PerServer}) for key={Key}; waiting for return (global={Total}/{Max})",
                        _maxPerServer, connectionKey, _totalActiveConnections, _maxGlobal);
                else
                    _logger.LogWarning("[POOL] Global cap reached ({Global}); waiting for connection return (key={Key}, per-server={PerServer}/{Max})",
                        _maxGlobal, connectionKey, _connectionCounts.GetOrAdd(connectionKey, 0), _maxPerServer);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var acquired = await _returnSignal.WaitAsync(_connectionTimeout, cancellationToken);
                if (!acquired)
                    throw new TimeoutException(
                        $"[POOL] No connection available for key '{connectionKey}' after {_connectionTimeout.TotalSeconds:F0}s. " +
                        $"Per-server cap: {_maxPerServer}, global cap: {_maxGlobal}, total active: {_totalActiveConnections}.");

                _logger.LogInformation("[POOL] Connection available after {Ms}ms wait (key={Key})", sw.ElapsedMilliseconds, connectionKey);
                // Loop back and try to take a slot now that one was released.
            }
        }

        /// <summary>
        /// Returns a rented connection: CLOSES it (an open one goes back to SqlClient's pool, which resets its session on
        /// the next open), releases its slot and signals one waiting caller. Safe on a connection that is already closed,
        /// broken or null.
        /// </summary>
        public void ReturnConnection(IDbConnection connection, string connectionString)
        {
            if (connection == null) return;
            try { connection.Dispose(); } catch (Exception ex) { _logger.LogDebug(ex, "[ConnPool] Dispose returned connection failed"); }
            ReleaseSlot(GetConnectionKey(connectionString));
            if (!_disposed) _returnSignal.Release();
        }

        /// <summary>
        /// Releases one reserved slot for <paramref name="connectionKey"/>: decrements the
        /// per-server count and, only if a slot was actually held, the global counter too.
        /// The single source of truth for slot release — every dispose/return path routes
        /// through here so the per-server and global counters can never diverge, and neither
        /// can go negative when a connection the pool never counted is handed back.
        /// </summary>
        private void ReleaseSlot(string connectionKey)
        {
            bool held;
            lock (_countLock)
            {
                if (_connectionCounts.TryGetValue(connectionKey, out var v) && v > 0)
                {
                    _connectionCounts[connectionKey] = v - 1;
                    held = true;
                }
                else
                {
                    held = false;
                }
            }
            if (held) Interlocked.Decrement(ref _totalActiveConnections);
        }

        /// <summary>
        /// Creates a consistent key from connection string for pooling
        /// </summary>
        private static string GetConnectionKey(string connectionString)
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(connectionString);
                return $"{builder.DataSource}|{builder.InitialCatalog}|{builder.UserID}";
            }
            catch
            {
                return connectionString.GetHashCode().ToString();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _returnSignal.Dispose();
            _connectionCounts.Clear();
            Interlocked.Exchange(ref _totalActiveConnections, 0);
        }
    }
}
