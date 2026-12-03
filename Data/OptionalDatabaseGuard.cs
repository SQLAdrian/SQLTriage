/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SQLTriage.Data
{
    /// <summary>What the guard read in <c>master</c> about one database, for one login on one instance.</summary>
    public enum OptionalDatabaseState
    {
        /// <summary>The database exists under exactly the requested name, is ONLINE, and this login can open it.</summary>
        Available,
        /// <summary><c>HAS_DBACCESS</c> returned NULL: no database has this name, or this login cannot see it.</summary>
        Absent,
        /// <summary><c>HAS_DBACCESS</c> returned 0: the database exists but this login cannot open it
        /// (Microsoft also returns 0 for an OFFLINE or SUSPECT database, and for a single-user one in use).</summary>
        NoAccess,
        /// <summary><c>HAS_DBACCESS</c> returned 1 but <c>sys.databases.state</c> is not 0 (ONLINE), or the
        /// name the server matched is not the requested one.</summary>
        NotOnline,
        /// <summary>Refused before any server call: empty, over 128 characters, leading or trailing
        /// whitespace, or a control character (I5).</summary>
        InvalidName,
    }

    /// <summary>The typed "optional database unavailable" result (I1). <see cref="Message"/> is the I6 text.</summary>
    public sealed record OptionalDatabaseUnavailable(string Database, OptionalDatabaseState State)
    {
        public string Message => OptionalDatabaseGuard.UnavailableText(Database, State);
    }

    /// <summary>
    /// Thrown by <see cref="OptionalDatabaseGuard.OpenAsync"/> INSTEAD of opening a connection whose initial
    /// database the instance cannot open for this login. It carries the typed
    /// <see cref="OptionalDatabaseUnavailable"/> result, and its message is the I6 text a caller can render.
    ///
    /// <para>Why an exception and not a result object: the opener returns <c>Task&lt;SqlConnection&gt;</c> so
    /// the session-safety census keeps seeing every command built on it as a monitored-server site (its taint
    /// travels through a connection-typed return, and a wrapper class would launder it). It is NOT a
    /// <see cref="SqlException"/>, so the per-server resilience pipeline neither retries it nor counts it
    /// toward the circuit breaker (<c>ResilienceService.GetServerPipeline</c> counts only a SqlException that
    /// <c>ServerAnswerClassifier.CountsAgainstServer</c> calls a no-answer; any other exception is never counted).</para>
    /// </summary>
    public sealed class OptionalDatabaseUnavailableException : InvalidOperationException
    {
        public OptionalDatabaseUnavailableException(OptionalDatabaseUnavailable unavailable)
            : base(unavailable.Message)
        {
            Unavailable = unavailable;
        }

        public OptionalDatabaseUnavailable Unavailable { get; }
    }

    /// <summary>One row of the guard's <c>master</c> read. Every column is nullable because every one can be.</summary>
    public sealed record OptionalDatabaseRow(
        int? HasDbAccess,
        string? VisibleName,
        int? State,
        bool? IsAutoCloseOn,
        string? StatusProperty,
        string? IdName);

    /// <summary>A replacement for the guard's <c>master</c> read, for unit tests. Production passes none.</summary>
    public interface IOptionalDatabaseAvailabilitySource
    {
        Task<OptionalDatabaseRow> ReadAsync(string masterConnectionString, string database, CancellationToken cancellationToken);
    }

    /// <summary>
    /// THE INVARIANT (I1, lane dashboards-sqlwatch-absent-db, 2026-09-30): no connection SQLTriage opens names
    /// an initial database that the instance does not have or that this login cannot open. Such an open is
    /// refused by SQL Server at LOGIN, and it writes <c>Login failed ... Failed to open the explicitly
    /// specified database</c> (error 18456, state 38) into the client's error log and security audit, where it
    /// reads as a broken or hostile tool. So every open whose initial database is not a system database
    /// (<c>master</c>, <c>msdb</c>, <c>tempdb</c>, <c>model</c>) comes through <see cref="OpenAsync"/>, which
    /// first asks, from a read made in <c>master</c> as the SAME login on the SAME instance, whether that
    /// database is ONLINE and <c>HAS_DBACCESS</c> = 1, and opens it only after a yes.
    ///
    /// <para><b>THE CENSUS THAT HOLDS THE SET</b> is <c>OptionalDatabaseOpenCensusTests</c>: it enumerates, from
    /// the compiled IL, every call that can set an initial database (<c>SqlConnectionStringBuilder.InitialCatalog</c>
    /// and its indexer, <c>ServerConnection.GetConnectionString(string, string)</c>,
    /// <c>SqlServerConnectionFactory.CreateConnection(string)</c>, <c>ChangeDatabase</c>) and fails for any
    /// site whose database is not a system-name literal, is not inside this class, and is not a named
    /// exemption with its reason. Add a new optional-database open by calling this class, never by building
    /// the string yourself.</para>
    ///
    /// <para><b>ONE PROCESS-WIDE CACHE</b> (<see cref="Shared"/>), because DI builds two connection factories.
    /// It is keyed by data source + authentication identity + database, never by the raw connection string
    /// and never by a password (a SQL login's password is represented by a SHA-256 prefix only), so an edited
    /// server record produces a NEW key and needs no invalidation hook. Entries expire by timestamp after
    /// <see cref="DefaultTtl"/>; there is no timer. A failed open after a yes removes its entry, so the next
    /// call reads again.</para>
    ///
    /// <para><b>I5, THE NAME.</b> A name is sent as an initial catalog only if it is exactly a database on
    /// that instance. Before any server call the guard refuses an empty name, one over 128 characters, one
    /// with leading or trailing whitespace, and one with any control character, and logs each distinct
    /// refused name once, escaped. A name that passes is matched by the server itself: <c>HAS_DBACCESS</c>
    /// returns NULL for a name that is not a database (a literal backslash-r suffix included), and the name
    /// <c>sys.databases</c> matched must equal the requested one, ignoring case only.</para>
    /// </summary>
    public sealed class OptionalDatabaseGuard
    {
        /// <summary>How long one answer is reused. Short on purpose: a database created or granted later
        /// becomes visible within a minute, and a panel refresh (5-15 s) costs one master read a minute.</summary>
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);

        /// <summary>The one process-wide guard every production open uses.</summary>
        public static OptionalDatabaseGuard Shared { get; } = new(source: null, clock: null, ttl: DefaultTtl);

        private readonly IOptionalDatabaseAvailabilitySource? _source;
        private readonly Func<DateTime> _clock;
        private readonly TimeSpan _ttl;
        private readonly ConcurrentDictionary<string, (OptionalDatabaseState State, DateTime ExpiresUtc)> _cache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _loggedRefusals = new(StringComparer.Ordinal);
        private const int MaxLoggedRefusals = 256;

        /// <param name="source">Null in production: the guard runs its own <c>master</c> read
        /// (<see cref="ReadFromMasterAsync"/>). Tests pass a fake.</param>
        /// <param name="clock">UTC clock; null means <see cref="DateTime.UtcNow"/>.</param>
        /// <param name="ttl">Cache lifetime of one answer.</param>
        public OptionalDatabaseGuard(IOptionalDatabaseAvailabilitySource? source, Func<DateTime>? clock, TimeSpan ttl)
        {
            _source = source;
            _clock = clock ?? (() => DateTime.UtcNow);
            _ttl = ttl;
        }

        /// <summary>The four system databases every login can name as an initial catalog.</summary>
        public static bool IsSystemDatabase(string? name) =>
            string.Equals(name, "master", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "msdb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tempdb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "model", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// I5's cheap refusal, before any server call. True when <paramref name="name"/> may be ASKED about;
        /// whether it is a database is the server's answer, not this method's.
        /// Guarded by <c>OptionalDatabaseGuardTests</c> (mutation d of the lane weakens it to a control-character
        /// check and those tests go red).
        /// </summary>
        public static bool IsWellFormedName(string? name, out string reason)
        {
            if (string.IsNullOrEmpty(name)) { reason = "it is empty"; return false; }
            if (name.Length > 128) { reason = "it is longer than 128 characters"; return false; }
            if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[name.Length - 1]))
            {
                reason = "it has leading or trailing whitespace";
                return false;
            }
            foreach (var c in name)
            {
                if (char.IsControl(c)) { reason = "it contains a control character"; return false; }
            }
            reason = "";
            return true;
        }

        /// <summary>The I6 text: what was read, never "not installed" alone, because the login case is real.</summary>
        public static string UnavailableText(string database, OptionalDatabaseState state) => state switch
        {
            OptionalDatabaseState.InvalidName =>
                $"'{Escape(database)}' is not a valid database name, so SQLTriage did not send it to the server.",
            _ => UnavailableText(database),
        };

        /// <summary>The I6 sentence for a database the guard read as unavailable (absent, no access, or not
        /// online). The dashboard's panel-level gate renders exactly this.</summary>
        public static string UnavailableText(string database) =>
            $"{database} is not on this instance, or this login cannot open it.";

        /// <summary>
        /// Opens a connection to <paramref name="database"/> on the server and login of
        /// <paramref name="connectionString"/> (whatever catalog that string names). A system database opens
        /// directly. Any other opens only after this guard's <c>master</c> read says Available; otherwise it
        /// throws <see cref="OptionalDatabaseUnavailableException"/> and NO connection with that initial
        /// database is attempted. A null or empty <paramref name="database"/> means <c>master</c>: SQLTriage never
        /// chooses "the login's default database" on purpose.
        /// </summary>
        public async Task<SqlConnection> OpenAsync(string connectionString, string? database, CancellationToken cancellationToken = default)
        {
            var target = string.IsNullOrEmpty(database) ? "master" : database;
            var builder = new SqlConnectionStringBuilder(connectionString);
            string? key = null;

            if (!IsSystemDatabase(target))
            {
                var state = await CheckAsync(connectionString, target, cancellationToken);
                if (state != OptionalDatabaseState.Available)
                    throw new OptionalDatabaseUnavailableException(new OptionalDatabaseUnavailable(target, state));
                key = CacheKey(builder, target);
            }

            builder.InitialCatalog = target;
            var connection = new SqlConnection(builder.ConnectionString);
            try
            {
                await connection.OpenAsync(cancellationToken);
                return connection;
            }
            catch (SqlException)
            {
                // The database went away (or the grant was revoked) inside the cache lifetime: forget the
                // yes, so the next call reads master again instead of failing at login until expiry.
                if (key != null) _cache.TryRemove(key, out _);
                connection.Dispose();
                throw;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Whether <paramref name="database"/> can be opened as an initial catalog by the login of
        /// <paramref name="connectionString"/> on its server. A system database is Available without a read.
        /// The answer is cached for <see cref="DefaultTtl"/> (or the ttl this guard was built with); a read
        /// that throws (server unreachable) is NOT cached and the exception propagates, exactly as an open
        /// would have failed.
        /// </summary>
        public async Task<OptionalDatabaseState> CheckAsync(string connectionString, string database, CancellationToken cancellationToken = default)
        {
            if (IsSystemDatabase(database)) return OptionalDatabaseState.Available;
            if (!IsWellFormedName(database, out var reason))
            {
                LogRefusalOnce(database, reason);
                return OptionalDatabaseState.InvalidName;
            }

            var builder = new SqlConnectionStringBuilder(connectionString);
            var key = CacheKey(builder, database);
            var now = _clock();
            if (_cache.TryGetValue(key, out var hit) && hit.ExpiresUtc > now)
                return hit.State;

            builder.InitialCatalog = "master";
            var row = _source != null
                ? await _source.ReadAsync(builder.ConnectionString, database, cancellationToken)
                : await ReadFromMasterAsync(builder.ConnectionString, database, cancellationToken);
            var state = Decide(database, row);
            _cache[key] = (state, now + _ttl);
            return state;
        }

        /// <summary>Forgets every cached answer (tests; and a caller that knows the estate changed).</summary>
        public void Clear() => _cache.Clear();

        /// <summary>
        /// The decision over one <c>master</c> row. Pure, so every branch is unit-tested with no server.
        /// for OFFLINE, SUSPECT, or single-user in use by another user; NULL = not a valid database name.
        /// RESTORING, RECOVERING and EMERGENCY are undocumented there, so state = 0 (ONLINE) is required too.
        /// When <c>sys.databases</c> shows no row (a login denied VIEW ANY DATABASE sees only master, tempdb
        /// and what it owns) the read falls back to <c>DATABASEPROPERTYEX(@db, 'Status')</c> and
        /// <c>DB_NAME(DB_ID(@db))</c>; if those are NULL too the answer is unavailable, never a guess.
        /// </summary>
        public static OptionalDatabaseState Decide(string requested, OptionalDatabaseRow? row)
        {
            if (row == null || row.HasDbAccess == null) return OptionalDatabaseState.Absent;
            if (row.HasDbAccess != 1) return OptionalDatabaseState.NoAccess;

            if (row.VisibleName != null)
            {
                if (!string.Equals(row.VisibleName, requested, StringComparison.OrdinalIgnoreCase))
                    return OptionalDatabaseState.NotOnline;
                return row.State == 0 ? OptionalDatabaseState.Available : OptionalDatabaseState.NotOnline;
            }

            if (row.IdName == null || !string.Equals(row.IdName, requested, StringComparison.OrdinalIgnoreCase))
                return OptionalDatabaseState.Absent;
            return string.Equals(row.StatusProperty, "ONLINE", StringComparison.OrdinalIgnoreCase)
                ? OptionalDatabaseState.Available
                : OptionalDatabaseState.NotOnline;
        }

        /// <summary>
        /// The availability read, as the configured login, in <c>master</c>, through the session-safety
        /// preamble (<see cref="SqlSessionSafety.DefaultPrefix"/>: READ UNCOMMITTED, LOCK_TIMEOUT 5000). It is a
        /// monitored-server query site and <c>SessionSafetyCensusTests</c> sees it as one, guarded.
        /// </summary>
        internal static async Task<OptionalDatabaseRow> ReadFromMasterAsync(string masterConnectionString, string database, CancellationToken cancellationToken)
        {
            using var connection = new SqlConnection(masterConnectionString);
            await connection.OpenAsync(cancellationToken);
            using var command = connection.CreateCommand();
            command.CommandText = SqlSessionSafety.DefaultPrefix + AvailabilitySql;
            command.CommandTimeout = 15;
            command.Parameters.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = database });
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return new OptionalDatabaseRow(null, null, null, null, null, null);
            return new OptionalDatabaseRow(
                reader.IsDBNull(0) ? null : reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2)),
                reader.IsDBNull(3) ? null : reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }

        /// <summary>The read itself: one row, always, so "no such database" is a NULL HAS_DBACCESS rather than
        /// an empty result. <c>d.name = @db</c> matches under the server collation, which is why
        /// <see cref="Decide"/> compares the matched name with the requested one as well.</summary>
        internal const string AvailabilitySql =
            "SELECT HAS_DBACCESS(@db) AS has_access, d.name AS visible_name, d.state AS state, "
            + "d.is_auto_close_on AS is_auto_close_on, "
            + "CONVERT(nvarchar(128), DATABASEPROPERTYEX(@db, N'Status')) AS status_property, "
            + "DB_NAME(DB_ID(@db)) AS id_name "
            + "FROM (VALUES (1)) AS one(x) LEFT JOIN sys.databases AS d ON d.name = @db;";

        /// <summary>Data source + authentication identity + database. Never the raw string, never a password.</summary>
        internal static string CacheKey(SqlConnectionStringBuilder builder, string database)
        {
            var sb = new StringBuilder();
            sb.Append(builder.DataSource.Trim().ToUpperInvariant()).Append('\u001f');
            sb.Append(builder.Authentication).Append('\u001f');
            if (builder.IntegratedSecurity)
            {
                sb.Append("integrated");
            }
            else
            {
                sb.Append("user:").Append(builder.UserID);
                if (!string.IsNullOrEmpty(builder.Password))
                {
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.Password));
                    sb.Append(":pw:").Append(Convert.ToHexString(hash, 0, 8));
                }
            }
            sb.Append('\u001f').Append(database);
            return sb.ToString();
        }

        private void LogRefusalOnce(string? name, string reason)
        {
            var escaped = Escape(name ?? "");
            if (_loggedRefusals.Count >= MaxLoggedRefusals || !_loggedRefusals.TryAdd(escaped, 0)) return;
            Serilog.Log.Warning(
                "[OptionalDatabaseGuard] Refused database name '{Name}' because {Reason}. It was not sent to the server.",
                escaped, reason);
        }

        /// <summary>Control characters as \r, \n, \t or \uXXXX, so a refused name is readable in a log.</summary>
        internal static string Escape(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (var c in name)
            {
                if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (char.IsControl(c)) sb.Append("\\u").Append(((int)c).ToString("X4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
